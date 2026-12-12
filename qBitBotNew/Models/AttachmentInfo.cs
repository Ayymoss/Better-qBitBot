using NetCord;

namespace qBitBotNew.Models;

public sealed record AttachmentInfo(string Url, string ContentType, string FileName)
{
    // Config and log files people paste: Discord turns long messages into message.txt, and
    // compose files, qBittorrent.conf and logs get uploaded as-is.
    private static readonly HashSet<string> TextExtensions =
    [
        with(StringComparer.OrdinalIgnoreCase),
        ".txt", ".log", ".conf", ".cfg", ".ini", ".yml", ".yaml", ".json", ".toml", ".xml", ".env", ".md", ".sh", ".ps1"
    ];

    private static readonly HashSet<string> TextMediaTypes =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "application/json", "application/yaml", "application/x-yaml", "application/xml", "application/toml"
    ];

    public bool IsImage => ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    public bool IsText
    {
        get
        {
            var mediaType = ContentType.Split(';')[0].Trim();
            return mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                   || TextMediaTypes.Contains(mediaType)
                   || TextExtensions.Contains(Path.GetExtension(FileName));
        }
    }

    public static AttachmentInfo From(Attachment a) => new(a.Url, a.ContentType ?? "", a.FileName);

    public static List<AttachmentInfo> FromAll(IEnumerable<Attachment> attachments) =>
        attachments.Select(From).Where(a => a.IsImage || a.IsText).ToList();

    // Tells the model what was attached, so a text file isn't announced as an image. The output
    // must stay the same for a given message across requests, or the thread conversation cache
    // misses from that turn on.
    public static string Describe(IEnumerable<Attachment> attachments)
    {
        var parts = attachments.Select(From).Select(a =>
            a.IsImage ? "image"
            : a.IsText ? $"file {a.FileName}"
            : $"file {a.FileName} (unreadable type)").ToList();
        return parts.Count == 0 ? "" : $" [attached: {string.Join(", ", parts)}]";
    }
}
