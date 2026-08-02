#nullable enable
using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace CarsonCore
{
    /// <summary>
    /// Field ask — self-serve plugin updates: testers were re-sent the bundle zip by hand for
    /// every build. The gateway now publishes the newest bundle (server/CarsonGateway/
    /// UpdateFeed.cs: GET /v1/update/latest + /v1/update/download); the palette checks it once
    /// per session and offers an UPDATE button; this class does the deterministic work — fetch,
    /// sha256-verify, and swap the installed autoloader bundle in place.
    ///
    /// The swap has to work while AutoCAD HOLDS the loaded DLLs: a locked file cannot be
    /// deleted or overwritten, but NTFS allows RENAMING it — so every locked file is moved
    /// aside to *.ccold (this session keeps running the old code from the renamed files) and
    /// the new tree is copied in. The next AutoCAD start loads the new version; the *.ccold
    /// leftovers are swept on the next update check. Only a BUNDLE install can be updated this
    /// way — a dev NETLOAD build refuses with the git/build path instead.
    /// </summary>
    internal static class UpdateChecker
    {
        internal sealed class LatestInfo
        {
            public string Version = "";
            public long Size;
            public string Sha256 = "";
        }

        /// <summary>The running plugin version, normalized (assembly versions carry a 4th
        /// component the bundle zips don't).</summary>
        internal static string CurrentVersion
            => (Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0)).ToString();

        /// <summary>Whether <paramref name="candidate"/> is a strictly newer version than
        /// <paramref name="current"/>. Pure (eval-tested). Both sides are padded to four
        /// components before comparing, so "0.28.10" (zip name) equals "0.28.10.0" (assembly)
        /// instead of reading as older. Unparseable input is never "newer" — a garbage feed
        /// must not trigger an install.</summary>
        internal static bool IsNewer(string candidate, string current)
        {
            if (!Version.TryParse(Pad(candidate), out Version? c) || c == null)
                return false;
            if (!Version.TryParse(Pad(current), out Version? v) || v == null)
                return false;
            return c > v;
        }

        private static string Pad(string s)
        {
            s = (s ?? "").Trim().TrimStart('v', 'V');
            int dots = 0;
            foreach (char ch in s)
                if (ch == '.') dots++;
            while (dots < 3) { s += ".0"; dots++; }
            return s;
        }

        /// <summary>The GlenleyCore.bundle root containing <paramref name="assemblyPath"/>,
        /// or null when the path is not inside a *.bundle folder (a dev NETLOAD build from
        /// load\ — updating that means git pull + build, not a zip swap). Pure (eval-tested).</summary>
        internal static string? BundleRootFrom(string assemblyPath)
        {
            try
            {
                for (string? d = Path.GetDirectoryName(assemblyPath); d != null; d = Path.GetDirectoryName(d))
                    if (Path.GetFileName(d).EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
                        return d;
            }
            catch { }
            return null;
        }

        /// <summary>Ask the gateway for the newest published bundle. Null when the gateway has
        /// nothing published; throws on network/config trouble (the caller decides whether that
        /// is silent — the background check — or reported — the explicit button).</summary>
        internal static async Task<LatestInfo?> FetchLatestAsync()
        {
            string? gw = LlmAuth.GatewayUrl;
            if (gw == null)
                throw new InvalidOperationException(
                    "updates come from the Glenley gateway — set CARSON_GATEWAY_URL (installed " +
                    "builds have it; direct-Anthropic dev builds update via git pull + build)");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            string body = await http.GetStringAsync(gw + "/v1/update/latest");
            var o = JsonNode.Parse(body) as JsonObject;
            string version = o?["version"]?.GetValue<string>() ?? "";
            if (version.Length == 0)
                return null;
            return new LatestInfo
            {
                Version = version,
                Size = o?["size"]?.GetValue<long>() ?? 0,
                Sha256 = o?["sha256"]?.GetValue<string>() ?? "",
            };
        }

        /// <summary>Download the published bundle, verify its sha256, and swap it into the
        /// installed GlenleyCore.bundle. Returns the final user-facing message; throws with a
        /// teach-the-fix message on any failure (nothing half-installed: the swap only starts
        /// after the zip fully downloaded AND verified).</summary>
        internal static async Task<string> DownloadAndInstallAsync(Action<string> note)
        {
            string? bundle = BundleRootFrom(Assembly.GetExecutingAssembly().Location);
            if (bundle == null)
                throw new InvalidOperationException(
                    "this is a dev NETLOAD build (not the installed bundle) — update it with git " +
                    "pull + dotnet build, or install the bundle once with deploy\\Core.ps1");

            LatestInfo? latest = await FetchLatestAsync();
            if (latest == null)
                return "no update is published on the gateway yet — you are on v" + CurrentVersion;
            if (!IsNewer(latest.Version, CurrentVersion))
                return $"already up to date (installed v{CurrentVersion}, published v{latest.Version})";

            string work = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CarsonCore", "updates");
            Directory.CreateDirectory(work);
            string zip = Path.Combine(work, $"GlenleyCore-{latest.Version}.zip");

            note($"downloading v{latest.Version}" +
                 (latest.Size > 0 ? $" ({latest.Size / 1048576.0:0.0} MB)…" : "…"));
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            using (Stream src = await http.GetStreamAsync(LlmAuth.GatewayUrl + "/v1/update/download"))
            using (FileStream dst = File.Create(zip))
                await src.CopyToAsync(dst);

            if (latest.Sha256.Length > 0)
            {
                string sha;
                using (FileStream s = File.OpenRead(zip))
                using (var alg = SHA256.Create())
                    sha = BitConverter.ToString(alg.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
                if (!string.Equals(sha, latest.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(zip); } catch { }
                    throw new InvalidOperationException(
                        "the downloaded update failed its sha256 check (corrupted or tampered " +
                        "transfer) — nothing was installed; try again");
                }
            }

            note("installing into " + bundle + "…");
            string extract = Path.Combine(work, "extract-" + latest.Version);
            if (Directory.Exists(extract))
                Directory.Delete(extract, true);
            ZipFile.ExtractToDirectory(zip, extract);
            string? newBundle = Directory.Exists(Path.Combine(extract, "GlenleyCore.bundle"))
                ? Path.Combine(extract, "GlenleyCore.bundle")
                : null;
            if (newBundle == null)
                throw new InvalidOperationException(
                    "the published zip has no GlenleyCore.bundle inside — publish the zip that " +
                    "deploy\\make-bundle.ps1 produces");

            SweepOld(bundle);
            SwapTree(newBundle, bundle);
            try { Directory.Delete(extract, true); } catch { }

            return $"update v{latest.Version} installed — RESTART AutoCAD to load it " +
                   $"(this session keeps running v{CurrentVersion}; nothing else to do)";
        }

        /// <summary>Replace <paramref name="dest"/>'s files with <paramref name="src"/>'s. A
        /// file AutoCAD holds locked cannot be deleted — it is renamed aside to *.ccold (allowed
        /// on NTFS even while loaded) so the copy can land.</summary>
        private static void SwapTree(string src, string dest)
        {
            Directory.CreateDirectory(dest);
            foreach (string file in Directory.GetFiles(dest))
            {
                if (file.EndsWith(".ccold", StringComparison.OrdinalIgnoreCase))
                    continue;
                try { File.Delete(file); }
                catch { File.Move(file, file + "." + DateTime.UtcNow.Ticks + ".ccold"); }
            }
            foreach (string file in Directory.GetFiles(src))
            {
                string target = Path.Combine(dest, Path.GetFileName(file));
                File.Copy(file, target, overwrite: true);
            }
            foreach (string sub in Directory.GetDirectories(src))
                SwapTree(sub, Path.Combine(dest, Path.GetFileName(sub)));
        }

        /// <summary>Best-effort sweep of *.ccold leftovers from a previous update (they unlock
        /// once the AutoCAD session that held them exits).</summary>
        internal static void SweepOld(string bundle)
        {
            try
            {
                foreach (string f in Directory.GetFiles(bundle, "*.ccold", SearchOption.AllDirectories))
                    try { File.Delete(f); } catch { /* still locked — next time */ }
            }
            catch { }
        }

        /// <summary>The installed bundle root of THIS running plugin, or null (dev build).</summary>
        internal static string? InstalledBundle()
            => BundleRootFrom(Assembly.GetExecutingAssembly().Location);
    }
}
