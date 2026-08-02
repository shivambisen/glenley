using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace CarsonGateway;

/// <summary>
/// The plugin auto-update feed. Publishing an update is a FILE DROP, not a deploy: copy the
/// bundle zip that deploy\make-bundle.ps1 produced (GlenleyCore-&lt;version&gt;.zip) into
/// &lt;CARSON_DATA_DIR&gt;/updates/ and every client's palette offers the update on its next
/// check — no re-sending zips to testers by hand. The highest version present wins, so old
/// zips can stay for rollback (delete the newer file to roll the feed back). The sha256 rides
/// in /v1/update/latest and the client verifies the download against it before installing.
/// </summary>
internal static class UpdateFeed
{
    private static string dir = "";

    // sha256 is ~seconds on a large zip — cache per (length, mtime) so /latest stays cheap.
    private static readonly ConcurrentDictionary<string, (long Len, DateTime Mtime, string Sha)> shaCache = new();

    public static void Init(string dataDir)
    {
        dir = Path.Combine(dataDir, "updates");
        try { Directory.CreateDirectory(dir); }
        catch { /* surfaced as an empty feed, not a crash */ }
    }

    public sealed record Latest(string Version, string Path, string File, long Size, string Sha256);

    /// <summary>The newest published bundle, or null when nothing is published. Errors read as
    /// "no update" — the feed must never take the gateway down.</summary>
    public static Latest? Scan()
    {
        try
        {
            Latest? best = null;
            Version? bestV = null;
            foreach (string path in Directory.GetFiles(dir, "GlenleyCore-*.zip"))
            {
                string stem = Path.GetFileNameWithoutExtension(path);
                string vs = stem.Substring("GlenleyCore-".Length);
                if (!Version.TryParse(vs, out Version? v) || v == null)
                    continue;
                if (bestV != null && v <= bestV)
                    continue;
                var fi = new FileInfo(path);
                best = new Latest(vs, path, fi.Name, fi.Length, Sha256Of(path, fi));
                bestV = v;
            }
            return best;
        }
        catch { return null; }
    }

    private static string Sha256Of(string path, FileInfo fi)
    {
        if (shaCache.TryGetValue(path, out (long Len, DateTime Mtime, string Sha) c)
            && c.Len == fi.Length && c.Mtime == fi.LastWriteTimeUtc)
            return c.Sha;
        using FileStream s = File.OpenRead(path);
        string sha = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
        shaCache[path] = (fi.Length, fi.LastWriteTimeUtc, sha);
        return sha;
    }
}
