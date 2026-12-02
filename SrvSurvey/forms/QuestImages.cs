using SrvSurvey.game;
using SrvSurvey.quests;
using System.Drawing.Drawing2D;

namespace SrvSurvey.forms.playComms;

/// <summary>
/// Loads and holds message images for Quest Comms: thumbnails (by hash) and the single full-size image currently on screen.
/// Must only be used from the UI thread.
/// </summary>
internal class QuestImages : IDisposable
{
    public const int thumbHeight = 64;
    public const int thumbMaxWidth = 128;

    private readonly Form form;
    private readonly Dictionary<string, Bitmap> thumbs = [];
    private readonly Dictionary<string, string> errors = [];
    private readonly HashSet<string> loadingThumbs = [];
    private string? fullHash;
    private Bitmap? full;
    private bool disposed;

    public QuestImages(Form form)
    {
        this.form = form;
    }

    public void Dispose()
    {
        disposed = true;
        foreach (var thumb in thumbs.Values) thumb.Dispose();
        thumbs.Clear();
        releaseFull();
    }

    private static string? hashOf(PlayQuest pq, string name) => pq.quest.assets.GetValueOrDefault(name);

    /// <summary> Returns an error message if the image failed to load </summary>
    public string? getError(PlayQuest pq, string name)
    {
        var hash = hashOf(pq, name);
        return hash == null ? $"Unknown image: {name}" : errors.GetValueOrDefault(hash);
    }

    /// <summary> Returns the thumbnail at the given height (default: thumbHeight), or null if it is not ready yet (in which case loading begins) </summary>
    public Bitmap? getThumb(PlayQuest pq, string name, int height = thumbHeight)
    {
        var hash = hashOf(pq, name);
        if (hash == null || errors.ContainsKey(hash)) return null;

        var key = $"{hash}@{height}";
        if (thumbs.TryGetValue(key, out var thumb)) return thumb;

        if (loadingThumbs.Add(key))
        {
            // (the default size never enlarges, other sizes scale to exactly the requested height)
            var maxWidth = height == thumbHeight ? thumbMaxWidth : int.MaxValue;
            load(pq, name, hash, src => makeThumb(src, height, maxWidth, height != thumbHeight), bmp =>
            {
                loadingThumbs.Remove(key);
                thumbs[key] = bmp;
            });
        }
        return null;
    }

    /// <summary> Returns the full-size image, or null if it is not ready yet (in which case loading begins). Any other full-size image is released. </summary>
    public Bitmap? getFull(PlayQuest pq, string name)
    {
        var hash = hashOf(pq, name);
        if (hash == null || errors.ContainsKey(hash)) return null;
        if (fullHash == hash) return full; // (null whilst still loading)

        releaseFull();
        fullHash = hash;
        load(pq, name, hash, bmp => bmp, bmp =>
        {
            // keep it only if it is still the one wanted
            if (fullHash == hash)
                full = bmp;
            else
                bmp.Dispose();
        });
        return null;
    }

    /// <summary> Releases the full-size image, if any </summary>
    public void releaseFull()
    {
        fullHash = null;
        full?.Dispose();
        full = null;
    }

    private void load(PlayQuest pq, string name, string hash, Func<Bitmap, Bitmap> transform, Action<Bitmap> onLoaded)
    {
        Task.Run(async () =>
        {
            try
            {
                var bytes = await QuestAssets.getBytesAsync(pq, name);
                using var ms = new MemoryStream(bytes);
                using var img = Image.FromStream(ms);
                var bmp = new Bitmap(img); // copy, so nothing is left referencing the stream
                var result = transform(bmp);
                if (result != bmp) bmp.Dispose();
                return (bmp: (Bitmap?)result, error: (string?)null);
            }
            catch (Exception ex)
            {
                Game.log($"QuestImages: failed to load '{name}' for quest: {pq.id}: {ex.Message}");
                return (bmp: (Bitmap?)null, error: (string?)ex.Message);
            }
        }).continueOnMain(form, rslt =>
        {
            if (disposed)
            {
                rslt.bmp?.Dispose();
                return;
            }

            if (rslt.bmp == null)
            {
                errors[hash] = rslt.error ?? "?";
                loadingThumbs.RemoveWhere(k => k.StartsWith(hash));
            }
            else
            {
                onLoaded(rslt.bmp);
            }
            form.Invalidate();
        });
    }

    private static Bitmap makeThumb(Bitmap src, int maxHeight, int maxWidth, bool allowEnlarge)
    {
        // scale to fit, preserving aspect ratio
        var scale = Math.Min((float)maxHeight / src.Height, (float)maxWidth / src.Width);
        if (!allowEnlarge) scale = Math.Min(1f, scale);
        var w = Math.Max(1, (int)(src.Width * scale));
        var h = Math.Max(1, (int)(src.Height * scale));

        var thumb = new Bitmap(w, h);
        using var g = Graphics.FromImage(thumb);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(src, 0, 0, w, h);
        return thumb;
    }
}
