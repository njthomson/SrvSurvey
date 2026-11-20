using SrvSurvey.quests;
using Xunit;

namespace SrvSurvey.Tests;

public class QuestAssetsTests : IDisposable
{
    private static readonly string tempRoot = Path.Combine(Path.GetTempPath(), "SrvSurvey.Tests", "QuestAssets");
    private static readonly byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    private static readonly byte[] jpgBytes = [0xFF, 0xD8, 0xFF, 0xE0, 4, 5, 6];

    private readonly string questFolder;

    static QuestAssetsTests()
    {
        // must happen before QuestAssets is first touched, as it captures its root folder statically
        Program.dataFolder = tempRoot;
    }

    public QuestAssetsTests()
    {
        questFolder = Path.Combine(tempRoot, "src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(questFolder);
    }

    public void Dispose()
    {
        try { Directory.Delete(questFolder, true); } catch { }
    }

    private static PlayQuest makeQuest(string fid, string id, bool dev, Dictionary<string, string>? assets = null)
    {
        var ps = new PlayState() { fid = fid };
        var pq = new PlayQuest()
        {
            parent = ps,
            dev = dev,
            quest = new DefQuest() { id = id, ver = 1, publisher = "Pub", title = "t", firstChapter = "c", assets = assets ?? [] },
        };
        ps.activeQuests.Add(pq);
        return pq;
    }

    private void writeFile(string name, byte[] bytes) => File.WriteAllBytes(Path.Combine(questFolder, name), bytes);

    [Fact]
    public void readAndValidate_acceptsPngAndJpg()
    {
        writeFile("a.png", pngBytes);
        writeFile("b.JPG", jpgBytes);

        Assert.Equal(pngBytes, QuestAssets.readAndValidate(questFolder, "a.png", "msg1"));
        Assert.Equal(jpgBytes, QuestAssets.readAndValidate(questFolder, "b.JPG", "msg1"));
    }

    [Theory]
    [InlineData("missing.png", "not found")]
    [InlineData("notes.txt", "must be one of")]
    [InlineData("../escape.png", "plain file name")]
    [InlineData("fake.png", "not a valid PNG or JPEG")]
    [InlineData("huge.png", "the limit is")]
    public void readAndValidate_rejectsBadFiles(string name, string expected)
    {
        writeFile("notes.txt", [1, 2, 3]);
        writeFile("fake.png", [1, 2, 3, 4, 5, 6, 7, 8, 9]);
        writeFile("huge.png", [.. pngBytes, .. new byte[DefQuest.maxAssetBytes]]);

        var ex = Assert.Throws<Exception>(() => QuestAssets.readAndValidate(questFolder, name, "msg1"));
        Assert.Contains(expected, ex.Message);
        Assert.Contains("msg1.md", ex.Message);
    }

    [Fact]
    public async Task cache_readPrunesAndClears()
    {
        var hashA = QuestAssets.hash(pngBytes);
        var hashB = QuestAssets.hash(jpgBytes);
        var pq = makeQuest("fid-cache", "q1", true, new() { ["a.png"] = hashA, ["b.jpg"] = hashB });

        QuestAssets.addToCache(pq, "a.png", hashA, pngBytes);
        QuestAssets.addToCache(pq, "b.jpg", hashB, jpgBytes);
        Assert.True(File.Exists(Path.Combine(QuestAssets.questFolder(pq), hashA + ".png")));
        Assert.Equal(jpgBytes, await QuestAssets.getBytesAsync(pq, "b.jpg"));

        // b.jpg no longer referenced -> pruned
        pq.quest.assets.Remove("b.jpg");
        QuestAssets.prune(pq);
        Assert.True(File.Exists(Path.Combine(QuestAssets.questFolder(pq), hashA + ".png")));
        Assert.False(File.Exists(Path.Combine(QuestAssets.questFolder(pq), hashB + ".jpg")));

        QuestAssets.clear(pq);
        Assert.False(Directory.Exists(QuestAssets.questFolder(pq)));
    }

    [Fact]
    public async Task getBytes_devQuestMissingFromCache_throws()
    {
        var pq = makeQuest("fid-missing", "q1", true, new() { ["a.png"] = "abc" });
        var ex = await Assert.ThrowsAsync<Exception>(() => QuestAssets.getBytesAsync(pq, "a.png"));
        Assert.Contains("re-import", ex.Message);

        await Assert.ThrowsAsync<Exception>(() => QuestAssets.getBytesAsync(pq, "unknown.png"));
    }

    [Fact]
    public void sweep_removesInactiveQuestsAndUnusedFiles()
    {
        var hashA = QuestAssets.hash(pngBytes);
        var hashB = QuestAssets.hash(jpgBytes);
        var active = makeQuest("fid-sweep", "active", false, new() { ["a.png"] = hashA });
        var paused = makeQuest("fid-sweep", "paused", false, new() { ["a.png"] = hashA });
        var otherCmdr = makeQuest("fid-other", "paused", false, new() { ["a.png"] = hashA });

        QuestAssets.addToCache(active, "a.png", hashA, pngBytes);
        QuestAssets.addToCache(active, "old.jpg", hashB, jpgBytes); // left over from an older version
        QuestAssets.addToCache(paused, "a.png", hashA, pngBytes);
        QuestAssets.addToCache(otherCmdr, "a.png", hashA, pngBytes);

        QuestAssets.sweep("fid-sweep", [active]);

        Assert.True(File.Exists(Path.Combine(QuestAssets.questFolder(active), hashA + ".png")));
        Assert.False(File.Exists(Path.Combine(QuestAssets.questFolder(active), hashB + ".jpg")));
        Assert.False(Directory.Exists(QuestAssets.questFolder(paused)));
        // another cmdr's cache is untouched
        Assert.True(Directory.Exists(QuestAssets.questFolder(otherCmdr)));

        QuestAssets.clear(active);
        QuestAssets.clear(otherCmdr);
    }

    [Fact]
    public void devAndPublishedCopiesUseSeparateFolders()
    {
        var dev = makeQuest("fid-sep", "q1", true);
        var pub = makeQuest("fid-sep", "q1", false);
        Assert.NotEqual(QuestAssets.questFolder(dev), QuestAssets.questFolder(pub));
    }
}
