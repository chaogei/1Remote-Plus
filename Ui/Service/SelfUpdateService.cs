using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Utils;
using _1RM.View.Utils;
using Shawn.Utils;
using Shawn.Utils.Wpf.Controls;
using Stylet;

namespace _1RM.Service
{
    /// <summary>
    /// Downloads a release zip from GitHub and swaps it into the installation folder.
    /// The running process cannot overwrite its own binaries, so the actual file copy is
    /// done by a small PowerShell script that waits for this process to exit, copies the
    /// staged files over the install dir (overwrite-only - user data in portable mode
    /// lives in the same folder and must survive), then relaunches the app.
    /// </summary>
    public static class SelfUpdateService
    {
        public const string ReleasesBase = "https://github.com/chaogei/1Remote-Plus/releases";

        /// <summary>
        /// Asset names mirror the packaging step of .github/workflows/build-on-dev-push.yml:
        /// 1Remote-{version}-net9-x64.zip / 1Remote-{version}-net9-x64-self-contained.zip,
        /// and Get-Version.ps1 keeps the pre-release suffix in the version string, so a
        /// beta tag like v1.3.0.18-beta pairs with 1Remote-1.3.0.18-beta-net9-x64.zip.
        /// </summary>
        public static string BuildAssetUrl(string version, bool selfContained)
        {
            var suffix = selfContained ? "-net9-x64-self-contained.zip" : "-net9-x64.zip";
            return $"{ReleasesBase}/download/v{version}/1Remote-{version}{suffix}";
        }

        /// <summary>
        /// A framework-dependent publish has no runtime next to the exe; a self-contained
        /// one carries coreclr.dll in the app folder.
        /// </summary>
        public static bool IsSelfContainedInstall()
            => File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "coreclr.dll"));

        public static bool HasWritePermission(string dir)
        {
            try
            {
                var probe = Path.Combine(dir, ".write-probe-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static async Task<long> DownloadAsync(string url, string destFile, IProgress<(long done, long total)>? progress, CancellationToken ct)
        {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd(Assert.APP_NAME + "-self-update");
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? -1L;
            using var input = await resp.Content.ReadAsStreamAsync(ct);
            using var output = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[64 * 1024];
            long read = 0;
            int n;
            while ((n = await input.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
            {
                await output.WriteAsync(buffer, 0, n, ct);
                read += n;
                progress?.Report((read, total));
            }
            if (read <= 0)
                throw new InvalidDataException("downloaded update package is empty");
            return read;
        }

        /// <summary>
        /// Extracts the zip into a staging dir and returns the folder that actually holds
        /// 1Remote.exe (root or a single nested folder), or null when the archive is not a
        /// valid release payload.
        /// </summary>
        public static string? ExtractAndValidate(string zipPath, string stagingDir)
        {
            if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true);
            Directory.CreateDirectory(stagingDir);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                if (zip.Entries.Any(e => string.Equals(e.Name, "1Remote.exe", StringComparison.OrdinalIgnoreCase)) == false)
                    return null;
                zip.ExtractToDirectory(stagingDir);
            }
            if (File.Exists(Path.Combine(stagingDir, "1Remote.exe")))
                return stagingDir;
            foreach (var sub in Directory.GetDirectories(stagingDir))
            {
                if (File.Exists(Path.Combine(sub, "1Remote.exe")))
                    return sub;
            }
            return null;
        }

        /// <summary>
        /// Writes the swap script and starts it detached. The script outlives this process:
        /// it waits for the app to exit, copies staged files over the install directory,
        /// relaunches the app, then deletes the staging folder (and itself with it).
        /// </summary>
        public static void LaunchUpdater(string payloadDir, string installDir, string exePath, string workRoot)
        {
            string Esc(string s) => s.Replace("'", "''");
            var scriptPath = Path.Combine(workRoot, "self-update.ps1");
            var logPath = Path.Combine(Path.GetTempPath(), Assert.APP_NAME + "-self-update.log");
            var script = $@"$ErrorActionPreference = 'Continue'
$procId = {Process.GetCurrentProcess().Id}
$src = '{Esc(payloadDir)}'
$dst = '{Esc(installDir)}'
$exe = '{Esc(exePath)}'
$workRoot = '{Esc(workRoot)}'
$log = '{Esc(logPath)}'
function Log($m) {{ ""$(Get-Date -Format o) $m"" | Out-File -FilePath $log -Append -Encoding utf8 }}
try {{
    Log 'waiting for the app to exit'
    for ($i = 0; $i -lt 90; $i++) {{
        if (-not (Get-Process -Id $procId -ErrorAction SilentlyContinue)) {{ break }}
        Start-Sleep -Seconds 1
    }}
    Log 'copying staged files over the install dir'
    Copy-Item -Path (Join-Path $src '*') -Destination $dst -Recurse -Force -ErrorAction Stop
    Log 'relaunching'
    Start-Process -FilePath $exe -WorkingDirectory $dst
    Log 'done'
}}
catch {{
    Log ""ERROR: $_""
    # never strand the user: even a half-copy leaves the previous exe worth retrying
    try {{ Start-Process -FilePath $exe -WorkingDirectory $dst }} catch {{}}
}}
Remove-Item -Path $workRoot -Recurse -Force -ErrorAction SilentlyContinue
";
            File.WriteAllText(scriptPath, script, new System.Text.UTF8Encoding(true));
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }

        /// <summary>
        /// The whole flow: confirm -> download with progress -> stage -> hand over to the
        /// updater script -> graceful exit. Falls back to opening the release page in the
        /// browser whenever self-updating is impossible.
        /// </summary>
        public static async Task RunUpdateFlowAsync(string? newVersionRaw, string fallbackPageUrl)
        {
            var version = (newVersionRaw ?? "").Trim().Trim('!');
            if (string.IsNullOrEmpty(version))
            {
                HyperlinkHelper.OpenUriBySystem(fallbackPageUrl);
                return;
            }

            void OfferBrowserFallback()
            {
                if (MessageBoxHelper.Confirm(IoC.Translate("The update could not be downloaded or prepared. Open the release page in your browser instead?")))
                    HyperlinkHelper.OpenUriBySystem(fallbackPageUrl);
            }

            // release assets ship x64 only
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            {
                HyperlinkHelper.OpenUriBySystem(fallbackPageUrl);
                return;
            }

            if (MessageBoxHelper.Confirm(
                    IoC.Translate("Download and install the new version now? The app will close, update itself, and restart automatically. Any open sessions will be disconnected.")
                    + "\r\n\r\nv" + version) == false)
                return;

            var installDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            if (HasWritePermission(installDir) == false)
            {
                if (MessageBoxHelper.Confirm(IoC.Translate("No write permission for the installation folder. Open the release page in your browser instead?")))
                    HyperlinkHelper.OpenUriBySystem(fallbackPageUrl);
                return;
            }

            var exePath = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exePath) || File.Exists(exePath) == false)
            {
                HyperlinkHelper.OpenUriBySystem(fallbackPageUrl);
                return;
            }

            var ring = IoC.Get<ProcessingRingViewModel>();
            long maskId = MaskLayerController.ShowMask(ring, null);
            void SetStatus(string msg) => Execute.OnUIThread(() => ring.ProcessingRingMessage = msg);

            var workRoot = Path.Combine(Path.GetTempPath(), Assert.APP_NAME + "-update-v" + version);
            bool updaterLaunched = false;
            try
            {
                if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
                Directory.CreateDirectory(workRoot);
                var zipPath = Path.Combine(workRoot, "update.zip");
                var url = BuildAssetUrl(version, IsSelfContainedInstall());

                var downloading = IoC.Translate("Downloading the update package...");
                SetStatus(downloading);
                var progress = new Progress<(long done, long total)>(p =>
                {
                    var mb = p.done / 1048576.0;
                    var tail = p.total > 0
                        ? $" / {p.total / 1048576.0:F1} MB ({p.done * 100 / p.total}%)"
                        : "";
                    SetStatus(downloading + $"\r\n{mb:F1} MB{tail}");
                });
                await DownloadAsync(url, zipPath, progress, CancellationToken.None);

                SetStatus(IoC.Translate("Preparing the update..."));
                var payloadDir = ExtractAndValidate(zipPath, Path.Combine(workRoot, "payload"));
                if (payloadDir == null)
                    throw new InvalidDataException("downloaded archive does not contain 1Remote.exe");

                LaunchUpdater(payloadDir, installDir, exePath, workRoot);
                updaterLaunched = true;

                SetStatus(IoC.Translate("Update prepared. The app is restarting..."));
                await Task.Delay(1200);
                App.Close();
            }
            catch (Exception ex)
            {
                MaskLayerController.HideMask(maskId);
                // once the updater script runs it owns workRoot - deleting it here would
                // yank the payload out from under the copy.
                if (updaterLaunched == false)
                {
                    try { if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true); } catch (Exception) { }
                }
                SimpleLogHelper.Error(ex);
                OfferBrowserFallback();
            }
        }
    }
}
