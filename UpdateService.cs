using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace n1ssan_launcher
{
    internal sealed record UpdateAsset(string Name, long Size, string DownloadUrl);

    internal sealed class UpdateInfo
    {
        public Version Current { get; init; } = new(0, 0, 0);
        public Version Latest { get; init; } = new(0, 0, 0);
        public string LatestTag { get; init; } = string.Empty;
        public int LatestBuild { get; init; }
        public UpdateAsset? DeltaAsset { get; init; }
        public UpdateAsset? FullAsset { get; init; }

        public UpdateAsset? SelectedAsset => DeltaAsset ?? FullAsset;
        public bool UsesDelta => DeltaAsset != null;
        public long DownloadBytes => SelectedAsset?.Size ?? 0;
    }

    internal sealed record UpdateProgress(long BytesReceived, long TotalBytes)
    {
        public double Fraction =>
            TotalBytes > 0
                ? Math.Clamp((double)BytesReceived / TotalBytes, 0.0, 1.0)
                : 0.0;
    }

    internal sealed class StagedUpdate
    {
        public string StagingRoot { get; init; } = string.Empty;
        public string PayloadRoot { get; init; } = string.Empty;
        public string InstallRoot { get; init; } = string.Empty;
        public string LatestTag { get; init; } = string.Empty;
        public List<string> ChangedFiles { get; init; } = new();
        public List<string> RemovedFiles { get; init; } = new();
        public bool UsedDelta { get; init; }
    }

    /// <summary>
    /// Checks the latest GitHub release before the DLL is injected, downloads
    /// the matching delta bundle when one exists (or the full win64 archive),
    /// stages only the changed files and applies them after restart.
    /// </summary>
    internal sealed class UpdateService
    {
        private const string LatestReleaseUrl =
            "https://api.github.com/repos/Cxncer/CS2-N1ssan-Main/releases/latest";
        private const string BuildMarkerAssetName = "n1ssan-build.json";

        private readonly HttpClient _client;

        public UpdateService()
        {
            _client = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(30)
            };
            _client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "n1ssan-launcher/" + LauncherVersion.Display);
            _client.DefaultRequestHeaders.Accept.ParseAdd(
                "application/vnd.github+json");
        }

        public async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
        {
            try
            {
                using HttpResponseMessage response = await _client.GetAsync(LatestReleaseUrl, ct);
                if (!response.IsSuccessStatusCode)
                {
                    StartupDiagnostics.Write(
                        $"[Update] Release check returned HTTP {(int)response.StatusCode}; continuing without an update gate.");
                    return null;
                }

                string body = await response.Content.ReadAsStringAsync(ct);
                using JsonDocument document = JsonDocument.Parse(body);
                JsonElement root = document.RootElement;

                string tag = root.TryGetProperty("tag_name", out JsonElement tagElement)
                    ? tagElement.GetString() ?? string.Empty
                    : string.Empty;

                if (!LauncherVersion.TryParse(tag, out Version latest) || latest < LauncherVersion.Number)
                    return null;

                var assets = new List<UpdateAsset>();
                if (root.TryGetProperty("assets", out JsonElement assetsElement) &&
                    assetsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement assetElement in assetsElement.EnumerateArray())
                    {
                        string? name = assetElement.TryGetProperty("name", out JsonElement nameElement)
                            ? nameElement.GetString()
                            : null;
                        string? url = assetElement.TryGetProperty("browser_download_url", out JsonElement urlElement)
                            ? urlElement.GetString()
                            : null;

                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                            continue;

                        long size = assetElement.TryGetProperty("size", out JsonElement sizeElement) &&
                                    sizeElement.TryGetInt64(out long parsedSize)
                            ? parsedSize
                            : 0;

                        assets.Add(new UpdateAsset(name, size, url));
                    }
                }

                string latestTag = LauncherVersion.ShortTag(latest);
                int remoteBuild = 0;

                // The same version number can still be a newer build. The release
                // publishes n1ssan-build.json for that case; without a newer marker
                // there is nothing to offer.
                if (latest == LauncherVersion.Number)
                {
                    UpdateAsset? marker = assets.FirstOrDefault(asset =>
                        string.Equals(asset.Name, BuildMarkerAssetName, StringComparison.OrdinalIgnoreCase));

                    if (marker == null)
                        return null;

                    remoteBuild = await ReadRemoteBuildAsync(marker.DownloadUrl, LauncherVersion.Number, ct);

                    if (remoteBuild <= LauncherVersion.Build)
                        return null;

                    StartupDiagnostics.Write(
                        $"[Update] Build marker for {latestTag}: local {LauncherVersion.Build}, release {remoteBuild}.");
                }

                string deltaName =
                    $"n1ssan-delta-from-{LauncherVersion.Display}-to-{latestTag}.zip";

                UpdateAsset? delta = assets.FirstOrDefault(asset =>
                    string.Equals(asset.Name, deltaName, StringComparison.OrdinalIgnoreCase));

                UpdateAsset? full = assets
                    .Where(asset => asset.Name.StartsWith("n1ssan-", StringComparison.OrdinalIgnoreCase) &&
                                    asset.Name.EndsWith("-win64.zip", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(asset => asset.Size)
                    .FirstOrDefault();

                if (delta == null && full == null)
                {
                    StartupDiagnostics.Write(
                        $"[Update] Release {latestTag} has no launcher asset; continuing.");
                    return null;
                }

                return new UpdateInfo
                {
                    Current = LauncherVersion.Number,
                    Latest = latest,
                    LatestTag = latestTag,
                    LatestBuild = remoteBuild,
                    DeltaAsset = delta,
                    FullAsset = full
                };
            }
            catch (Exception ex)
            {
                StartupDiagnostics.Write("[Update] Release check failed: " + ex.Message);
                return null;
            }
        }

        private async Task<int> ReadRemoteBuildAsync(
            string url,
            Version releaseVersion,
            CancellationToken ct)
        {
            try
            {
                using HttpResponseMessage response = await _client.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode)
                    return 0;

                string body = await response.Content.ReadAsStringAsync(ct);
                using JsonDocument document = JsonDocument.Parse(body);
                JsonElement root = document.RootElement;

                if (!root.TryGetProperty("build", out JsonElement buildElement) ||
                    !buildElement.TryGetInt32(out int build) || build <= 0)
                    return 0;

                if (root.TryGetProperty("version", out JsonElement versionElement))
                {
                    string versionText = versionElement.GetString() ?? string.Empty;
                    if (!LauncherVersion.TryParse(versionText, out Version markerVersion) ||
                        markerVersion != releaseVersion)
                        return 0;
                }

                return build;
            }
            catch (Exception ex)
            {
                StartupDiagnostics.Write("[Update] Could not read the build marker: " + ex.Message);
                return 0;
            }
        }

        public async Task<StagedUpdate> DownloadAndStageAsync(
            UpdateInfo info,
            IProgress<UpdateProgress>? progress,
            CancellationToken ct = default)
        {
            UpdateAsset asset = info.SelectedAsset
                ?? throw new InvalidOperationException("No update asset is available.");

            string stagingRoot = Path.Combine(
                Path.GetTempPath(),
                "n1ssan-update",
                info.LatestTag);

            if (Directory.Exists(stagingRoot))
                Directory.Delete(stagingRoot, recursive: true);

            Directory.CreateDirectory(stagingRoot);

            string zipPath = Path.Combine(stagingRoot, asset.Name);
            string extractRoot = Path.Combine(stagingRoot, "extracted");

            await DownloadFileAsync(asset, zipPath, progress, ct);

            ZipFile.ExtractToDirectory(zipPath, extractRoot, overwriteFiles: true);

            string payloadRoot = extractRoot;
            if (!info.UsesDelta)
            {
                string nested = Path.Combine(extractRoot, "n1ssan");
                if (Directory.Exists(nested))
                    payloadRoot = nested;
            }

            string installRoot = ResolveInstallRoot();
            List<string> removed = info.UsesDelta
                ? ReadRemovedFiles(payloadRoot)
                : new List<string>();

            var changed = new List<string>();

            foreach (string sourcePath in Directory.EnumerateFiles(payloadRoot, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(payloadRoot, sourcePath);

                if (string.Equals(relative, "delta.json", StringComparison.OrdinalIgnoreCase))
                    continue;

                string targetPath = Path.Combine(installRoot, relative);

                if (!File.Exists(targetPath) || !HashesMatch(targetPath, sourcePath))
                    changed.Add(relative);
            }

            StartupDiagnostics.Write(
                $"[Update] Staged {info.LatestTag} ({(info.UsesDelta ? "delta" : "full")}): " +
                $"{changed.Count} changed file(s), {removed.Count} removed file(s), install root {installRoot}.");

            return new StagedUpdate
            {
                StagingRoot = stagingRoot,
                PayloadRoot = payloadRoot,
                InstallRoot = installRoot,
                LatestTag = info.LatestTag,
                ChangedFiles = changed,
                RemovedFiles = removed,
                UsedDelta = info.UsesDelta
            };
        }

        private async Task DownloadFileAsync(
            UpdateAsset asset,
            string destination,
            IProgress<UpdateProgress>? progress,
            CancellationToken ct)
        {
            using HttpResponseMessage response = await _client.GetAsync(
                asset.DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                ct);

            response.EnsureSuccessStatusCode();

            long total = response.Content.Headers.ContentLength ?? asset.Size;

            await using Stream source = await response.Content.ReadAsStreamAsync(ct);
            await using FileStream target = File.Create(destination);

            var buffer = new byte[81920];
            long received = 0;

            while (true)
            {
                int read = await source.ReadAsync(buffer, ct);
                if (read <= 0)
                    break;

                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                progress?.Report(new UpdateProgress(received, total));
            }

            if (received == 0)
                throw new IOException("The update download was empty.");
        }

        private static List<string> ReadRemovedFiles(string payloadRoot)
        {
            var removed = new List<string>();
            string deltaPath = Path.Combine(payloadRoot, "delta.json");

            if (!File.Exists(deltaPath))
                return removed;

            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(deltaPath));
                if (document.RootElement.TryGetProperty("removed", out JsonElement removedElement) &&
                    removedElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in removedElement.EnumerateArray())
                    {
                        string? relative = item.GetString();
                        if (!string.IsNullOrWhiteSpace(relative))
                            removed.Add(relative);
                    }
                }
            }
            catch (Exception ex)
            {
                StartupDiagnostics.Write("[Update] Could not read delta.json: " + ex.Message);
            }

            return removed;
        }

        private static bool HashesMatch(string left, string right)
        {
            try
            {
                using FileStream leftStream = File.OpenRead(left);
                using FileStream rightStream = File.OpenRead(right);
                byte[] leftHash = SHA256.HashData(leftStream);
                byte[] rightHash = SHA256.HashData(rightStream);
                return leftHash.AsSpan().SequenceEqual(rightHash);
            }
            catch
            {
                return false;
            }
        }

        private static string ResolveInstallRoot()
        {
            string baseDirectory = Path.GetFullPath(AppContext.BaseDirectory);
            string parentDirectory = Path.GetFullPath(Path.Combine(baseDirectory, ".."));

            foreach (string candidate in new[] { baseDirectory, parentDirectory })
            {
                if (File.Exists(Path.Combine(candidate, "runtime", "node.exe")) &&
                    File.Exists(Path.Combine(candidate, "runtime", "bridge", "server.js")) &&
                    File.Exists(Path.Combine(candidate, "web", "dist", "index.html")))
                {
                    return candidate;
                }
            }

            return baseDirectory;
        }

        /// <summary>
        /// Starts a detached PowerShell script that waits for this launcher to
        /// exit, copies the changed files, deletes removed ones and relaunches.
        /// </summary>
        public static void LaunchApplyScript(StagedUpdate staged, int launcherPid)
        {
            string scriptPath = Path.Combine(staged.StagingRoot, "apply-update.ps1");
            string launcherExe = Path.Combine(staged.InstallRoot, "n1ssan-launcher.exe");

            var script = new System.Text.StringBuilder();
            script.AppendLine("$ErrorActionPreference = 'Stop'");
            script.AppendLine($"$launcherPid = {launcherPid}");
            script.AppendLine("while (Get-Process -Id $launcherPid -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 250 }");
            script.AppendLine($"$payload = '{Escape(staged.PayloadRoot)}'");
            script.AppendLine($"$root = '{Escape(staged.InstallRoot)}'");
            script.AppendLine("$files = @(");
            foreach (string relative in staged.ChangedFiles)
                script.AppendLine("  '" + Escape(relative) + "',");
            script.AppendLine(")");
            script.AppendLine("foreach ($rel in $files) {");
            script.AppendLine("  $src = Join-Path $payload $rel");
            script.AppendLine("  $dst = Join-Path $root $rel");
            script.AppendLine("  $dir = Split-Path -Parent $dst");
            script.AppendLine("  if (!(Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }");
            script.AppendLine("  Copy-Item -LiteralPath $src -Destination $dst -Force");
            script.AppendLine("}");
            script.AppendLine("$removed = @(");
            foreach (string relative in staged.RemovedFiles)
                script.AppendLine("  '" + Escape(relative) + "',");
            script.AppendLine(")");
            script.AppendLine("foreach ($rel in $removed) {");
            script.AppendLine("  $target = Join-Path $root $rel");
            script.AppendLine("  if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue }");
            script.AppendLine("}");
            script.AppendLine($"if (Test-Path -LiteralPath '{Escape(launcherExe)}') {{ Start-Process -FilePath '{Escape(launcherExe)}' -WorkingDirectory '{Escape(staged.InstallRoot)}' }}");

            File.WriteAllText(scriptPath, script.ToString());

            var startInfo = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = staged.StagingRoot
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-WindowStyle");
            startInfo.ArgumentList.Add("Hidden");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(scriptPath);

            Process.Start(startInfo);
        }

        private static string Escape(string value)
            => value.Replace("'", "''");
    }
}
