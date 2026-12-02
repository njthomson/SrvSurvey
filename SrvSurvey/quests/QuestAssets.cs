using SrvSurvey.game;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace SrvSurvey.quests;

/// <summary>
/// Manages quest asset files (eg: message images). Assets are identified by the SHA-256 of their contents and cached on disk,
/// per cmdr and per quest, at: {dataFolder}/quests/assets/{fid}/{publisher}-{id}/{hash}.{ext}
/// </summary>
internal static class QuestAssets
{
    public static readonly string[] allowedExtensions = [".png", ".jpg", ".jpeg"];

    private static readonly string rootFolder = Path.Combine(Program.dataFolder, "quests", "assets");

    /// <summary> Downloads currently in progress, by cache file path </summary>
    private static readonly ConcurrentDictionary<string, Task<byte[]>> inflight = new();

    #region paths + hashing

    private static string safeName(string txt)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(txt.Select(c => invalid.Contains(c) ? '_' : c));
    }

    private static string cmdrFolder(string fid) => Path.Combine(rootFolder, safeName(fid));

    private static string questFolderName(PlayQuest pq) => safeName($"{(pq.dev ? "dev-" : "")}{pq.publisher}-{pq.id}".ToLowerInvariant());

    public static string questFolder(PlayQuest pq) => Path.Combine(cmdrFolder(pq.parent.fid), questFolderName(pq));

    private static string cachePath(PlayQuest pq, string name, string hash) => Path.Combine(questFolder(pq), hash + Path.GetExtension(name).ToLowerInvariant());

    public static string hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary> Returns true if the bytes begin with a PNG or JPEG signature </summary>
    public static bool isImage(byte[] b)
    {
        var isPng = b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A;
        var isJpg = b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;
        return isPng || isJpg;
    }

    #endregion

    #region authoring (dev quests)

    /// <summary> Reads and validates an image file from a quest folder, throwing if it is not acceptable </summary>
    public static byte[] readAndValidate(string questFolder, string name, string msgId)
    {
        if (string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name)
            throw new Exception($"Image '{name}' must be a plain file name in the quest folder, in: {msgId}.md");

        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (!allowedExtensions.Contains(ext))
            throw new Exception($"Image '{name}' must be one of: {string.Join(", ", allowedExtensions)}, in: {msgId}.md");

        var filepath = Path.Combine(questFolder, name);
        if (!File.Exists(filepath))
            throw new Exception($"Image '{name}' not found in quest folder, in: {msgId}.md");

        var size = new FileInfo(filepath).Length;
        if (size > DefQuest.maxAssetBytes)
            throw new Exception($"Image '{name}' is {size / 1024}KB, the limit is {DefQuest.maxAssetBytes / 1024}KB, in: {msgId}.md");

        var bytes = File.ReadAllBytes(filepath);
        if (!isImage(bytes))
            throw new Exception($"Image '{name}' is not a valid PNG or JPEG file, in: {msgId}.md");

        return bytes;
    }

    /// <summary> Writes bytes into the cache for the given quest, if not already present </summary>
    public static void addToCache(PlayQuest pq, string name, string hash, byte[] bytes)
    {
        var filepath = cachePath(pq, name, hash);
        if (File.Exists(filepath)) return;

        Directory.CreateDirectory(Path.GetDirectoryName(filepath)!);
        var tempPath = filepath + ".tmp";
        File.WriteAllBytes(tempPath, bytes);
        File.Move(tempPath, filepath, true);
    }

    /// <summary> Uploads any of a quest's assets the server does not have yet. Returns null on success, otherwise an error message </summary>
    public static async Task<string?> uploadMissingAsync(PlayQuest pq, Action<string> onProgress)
    {
        var assets = pq.quest.assets;
        if (assets.Count == 0) return null;

        onProgress("Checking images ...");
        var missing = await Game.rcc.getMissingQuestAssets(pq.parent.fid, pq.publisher, pq.id, assets.Values.Distinct());
        if (missing == null) return "Failed to check which images need uploading";

        // upload each missing hash once (several names could share the same contents)
        var toUpload = missing.Select(hash => assets.First(x => x.Value == hash)).ToList();
        for (var n = 0; n < toUpload.Count; n++)
        {
            var (name, hash) = toUpload[n];
            onProgress($"Uploading image {n + 1} of {toUpload.Count}: {name} ...");

            var bytes = await getBytesAsync(pq, name);
            var error = await Game.rcc.uploadQuestAsset(pq.parent.fid, pq.publisher, pq.id, hash, bytes);
            if (error != null) return $"Failed to upload '{name}': {error}";
        }

        Game.log($"QuestAssets.uploadMissing: uploaded {toUpload.Count} of {assets.Count} assets for: {pq.id}");
        return null;
    }

    #endregion

    #region reading

    /// <summary> Returns the bytes of a named asset, from the disk cache or downloading it as needed </summary>
    public static Task<byte[]> getBytesAsync(PlayQuest pq, string name)
    {
        if (!pq.quest.assets.TryGetValue(name, out var hash))
            throw new Exception($"Unknown asset: '{name}' in quest: {pq.id}");

        var filepath = cachePath(pq, name, hash);
        if (File.Exists(filepath))
            return File.ReadAllBytesAsync(filepath);

        if (pq.dev)
            throw new Exception($"Asset '{name}' missing from cache, please re-import the quest");

        // share a single download between concurrent requests for the same file
        return inflight.GetOrAdd(filepath, _ => Task.Run(async () =>
        {
            try
            {
                return await download(pq, name, hash, filepath);
            }
            finally
            {
                inflight.TryRemove(filepath, out var _);
            }
        }));
    }

    private static async Task<byte[]> download(PlayQuest pq, string name, string hash, string filepath)
    {
        Game.log($"QuestAssets.download: {pq.id}/{name} ({hash})");
        var bytes = await Game.rcc.getQuestAsset(pq.parent.fid, pq.publisher, pq.id, hash);
        if (bytes == null) throw new Exception($"Failed to download asset: '{name}' for quest: {pq.id}");

        var actualHash = QuestAssets.hash(bytes);
        if (actualHash != hash) throw new Exception($"Downloaded asset '{name}' does not match expected hash: {hash} vs {actualHash}");

        // do not write to disk if the quest is no longer active (we may have been cleared whilst downloading)
        if (pq.parent.activeQuests.Contains(pq))
            addToCache(pq, name, hash, bytes);

        return bytes;
    }

    #endregion

    #region cleanup

    /// <summary> Deletes all cached assets for a quest </summary>
    public static void clear(PlayQuest pq)
    {
        deleteFolder(questFolder(pq));
    }

    /// <summary> Deletes cached files for a quest that are not referenced by its current assets </summary>
    public static void prune(PlayQuest pq)
    {
        var folder = questFolder(pq);
        if (!Directory.Exists(folder)) return;

        var keep = pq.quest.assets.Values.ToHashSet();
        foreach (var filepath in Directory.GetFiles(folder))
        {
            if (keep.Contains(Path.GetFileNameWithoutExtension(filepath))) continue;
            try
            {
                File.Delete(filepath);
            }
            catch (Exception ex)
            {
                Game.log($"QuestAssets.prune: failed to delete '{filepath}': {ex.Message}");
            }
        }
    }

    /// <summary> Deletes cached folders for quests that are not active, and prunes unused files from those that are </summary>
    public static void sweep(string fid, IEnumerable<PlayQuest> activeQuests)
    {
        var folder = cmdrFolder(fid);
        if (!Directory.Exists(folder)) return;

        var active = activeQuests.ToDictionary(pq => questFolderName(pq));
        foreach (var questFolder in Directory.GetDirectories(folder))
        {
            var pq = active.GetValueOrDefault(Path.GetFileName(questFolder));
            if (pq == null)
                deleteFolder(questFolder);
            else
                prune(pq);
        }
    }

    private static void deleteFolder(string folder)
    {
        if (!Directory.Exists(folder)) return;
        try
        {
            Game.log($"QuestAssets: deleting cache folder: {folder}");
            Directory.Delete(folder, true);
        }
        catch (Exception ex)
        {
            Game.log($"QuestAssets: failed to delete '{folder}': {ex.Message}");
        }
    }

    #endregion
}
