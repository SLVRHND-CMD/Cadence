using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed class UpdateService : IUpdateService
{
    internal const string LatestReleaseApiUrl = "https://api.github.com/repos/SLVRHND-CMD/ConsoleModePro/releases/latest";

    private readonly IAppLogger _logger;
    private readonly HttpClient _httpClient;
    private readonly Version _currentVersion;
    private readonly Func<ProcessStartInfo, bool> _processLauncher;

    public UpdateService(
        IAppLogger? logger = null,
        HttpClient? httpClient = null,
        Version? currentVersion = null,
        Func<ProcessStartInfo, bool>? processLauncher = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _currentVersion = currentVersion ?? ResolveCurrentVersion();
        _processLauncher = processLauncher ?? DefaultLaunchProcess;
    }

    internal static Version ResolveCurrentVersion()
    {
        Version? v = Assembly.GetExecutingAssembly().GetName().Version;
        if (v is null)
        {
            return new Version(1, 0, 0);
        }

        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    internal static bool TryParseSemVer(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        string cleaned = tag.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
        {
            cleaned = cleaned[1..];
        }

        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx >= 0)
        {
            cleaned = cleaned[..dashIdx];
        }

        int plusIdx = cleaned.IndexOf('+');
        if (plusIdx >= 0)
        {
            cleaned = cleaned[..plusIdx];
        }

        string[] parts = cleaned.Split('.');
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }

        if (!int.TryParse(parts[0], out int major) || major < 0 ||
            !int.TryParse(parts[1], out int minor) || minor < 0)
        {
            return false;
        }

        int build = 0;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out build) || build < 0))
        {
            return false;
        }

        version = new Version(major, minor, build);
        return true;
    }

    internal static bool IsNewerVersion(string? latestTag, Version currentVersion)
    {
        if (string.IsNullOrWhiteSpace(latestTag))
        {
            return false;
        }

        // Skip prerelease tags (e.g., v1.3.0-beta.1) for automatic updates.
        if (latestTag.Contains('-'))
        {
            return false;
        }

        if (!TryParseSemVer(latestTag, out Version parsed))
        {
            return false;
        }

        var normalizedCurrent = new Version(currentVersion.Major, currentVersion.Minor, Math.Max(0, currentVersion.Build));
        return parsed > normalizedCurrent;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        string currentLabel = FormatVersion(_currentVersion);
        try
        {
            string json = await FetchTextAsync(LatestReleaseApiUrl, acceptJson: true, cancellationToken).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out JsonElement tagEl)
                ? tagEl.GetString() ?? string.Empty
                : string.Empty;
            string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlEl)
                ? urlEl.GetString() ?? string.Empty
                : string.Empty;
            bool isPrerelease = root.TryGetProperty("prerelease", out JsonElement preEl) && preEl.ValueKind == JsonValueKind.True;

            if (isPrerelease || !IsNewerVersion(tag, _currentVersion))
            {
                return new UpdateCheckResult(
                    false,
                    currentLabel,
                    string.IsNullOrWhiteSpace(tag) ? currentLabel : tag,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    htmlUrl,
                    $"You're up to date ({currentLabel}).");
            }

            string? preferredAssetName = null;
            string? preferredAssetUrl = null;
            string? fallbackAssetName = null;
            string? fallbackAssetUrl = null;
            string? shaSumsUrl = null;

            if (root.TryGetProperty("assets", out JsonElement assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    string dlUrl = asset.TryGetProperty("browser_download_url", out JsonElement uEl) ? uEl.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dlUrl))
                    {
                        continue;
                    }

                    if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase))
                    {
                        shaSumsUrl = dlUrl;
                        continue;
                    }

                    if (name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase))
                    {
                        if (name.StartsWith("Cadence-", StringComparison.OrdinalIgnoreCase))
                        {
                            preferredAssetName = name;
                            preferredAssetUrl = dlUrl;
                        }
                        else if (fallbackAssetName is null)
                        {
                            fallbackAssetName = name;
                            fallbackAssetUrl = dlUrl;
                        }
                    }
                }
            }

            string finalName = preferredAssetName ?? fallbackAssetName ?? string.Empty;
            string finalUrl = preferredAssetUrl ?? fallbackAssetUrl ?? string.Empty;

            if (string.IsNullOrWhiteSpace(finalName) || string.IsNullOrWhiteSpace(finalUrl))
            {
                return new UpdateCheckResult(
                    false,
                    currentLabel,
                    tag,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    htmlUrl,
                    $"Release {tag} does not include a Windows x64 package yet.");
            }

            if (string.IsNullOrWhiteSpace(shaSumsUrl))
            {
                return new UpdateCheckResult(
                    false,
                    currentLabel,
                    tag,
                    string.Empty,
                    string.Empty,
                    finalName,
                    htmlUrl,
                    $"Release {tag} is missing SHA256SUMS.txt and cannot be verified safely.");
            }

            return new UpdateCheckResult(
                true,
                currentLabel,
                tag,
                finalUrl,
                shaSumsUrl,
                finalName,
                htmlUrl,
                $"Update {tag} is available.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new UpdateCheckResult(false, currentLabel, currentLabel, string.Empty, string.Empty, string.Empty, string.Empty, "Update check canceled.");
        }
        catch (Exception ex)
        {
            _logger.Warn("Updater", $"Update check failed: {ex.Message}");
            return new UpdateCheckResult(false, currentLabel, currentLabel, string.Empty, string.Empty, string.Empty, string.Empty, "Could not check for updates right now.");
        }
    }

    public async Task<UpdateApplyResult> DownloadAndStageUpdateAsync(
        UpdateCheckResult update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        if (!update.UpdateAvailable ||
            string.IsNullOrWhiteSpace(update.DownloadUrl) ||
            string.IsNullOrWhiteSpace(update.AssetName))
        {
            return new UpdateApplyResult(false, string.Empty, "No update is ready to download.");
        }

        if (string.IsNullOrWhiteSpace(update.Sha256SumsUrl))
        {
            return new UpdateApplyResult(false, string.Empty, "Update is missing SHA256SUMS.txt and was blocked for safety.");
        }

        string workRoot = Path.Combine(Path.GetTempPath(), $"cadence-update-{Guid.NewGuid():N}");
        string zipPath = Path.Combine(workRoot, update.AssetName);
        string payloadDir = Path.Combine(workRoot, "payload");

        try
        {
            Directory.CreateDirectory(workRoot);
            progress?.Report(new UpdateDownloadProgress(5, $"Downloading {update.LatestVersion}..."));
            await DownloadFileAsync(update.DownloadUrl, zipPath, progress, cancellationToken).ConfigureAwait(false);

            progress?.Report(new UpdateDownloadProgress(80, "Verifying SHA-256 checksum..."));
            string shaText = await FetchTextAsync(update.Sha256SumsUrl, acceptJson: false, cancellationToken).ConfigureAwait(false);
            string? expectedHash = UpscalerDownloader.ParseChecksumForFile(shaText, update.AssetName);
            if (string.IsNullOrWhiteSpace(expectedHash))
            {
                TryDeleteDirectory(workRoot);
                return new UpdateApplyResult(false, string.Empty, $"SHA256SUMS did not list '{update.AssetName}'. Update aborted.");
            }

            if (!VerifyFileSha256(zipPath, expectedHash))
            {
                TryDeleteDirectory(workRoot);
                return new UpdateApplyResult(false, string.Empty, "Update archive failed SHA-256 checksum verification. Update aborted.");
            }

            progress?.Report(new UpdateDownloadProgress(90, "Extracting update..."));
            UpscalerDownloader.ExtractZipSafely(zipPath, payloadDir);

            string? cadenceExe = FindNonEmptyFile(payloadDir, "Cadence.exe");
            string? legacyExe = FindNonEmptyFile(payloadDir, "ConsoleModePro.exe");
            string? hookDll = FindNonEmptyFile(payloadDir, NativeEngineService.HookDllFileName);
            if ((cadenceExe is null && legacyExe is null) || hookDll is null)
            {
                TryDeleteDirectory(workRoot);
                return new UpdateApplyResult(false, string.Empty, "Update package is missing required application files.");
            }

            string effectivePayloadDir = Path.GetDirectoryName(cadenceExe ?? legacyExe!) ?? payloadDir;
            TryDeleteFile(zipPath);

            progress?.Report(new UpdateDownloadProgress(100, $"Ready to install {update.LatestVersion}."));
            return new UpdateApplyResult(true, effectivePayloadDir, $"Update {update.LatestVersion} verified and staged.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteDirectory(workRoot);
            return new UpdateApplyResult(false, string.Empty, "Update download canceled.");
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(workRoot);
            _logger.Error("Updater", "Failed to download or stage update.", ex);
            return new UpdateApplyResult(false, string.Empty, $"Update failed: {ex.Message}");
        }
    }

    public bool LaunchStagedUpdateAndRequestExit(
        string stagingDir,
        string installDir,
        int currentPid,
        bool restartMinimizedToTray,
        out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(stagingDir) || !Directory.Exists(stagingDir))
        {
            error = "Staged update folder is missing.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(installDir))
        {
            error = "Installation folder path is empty.";
            return false;
        }

        string exeName = File.Exists(Path.Combine(stagingDir, "Cadence.exe"))
            ? "Cadence.exe"
            : "ConsoleModePro.exe";
        string launchArgs = restartMinimizedToTray ? "--tray" : string.Empty;
        string scriptPath = Path.Combine(Path.GetTempPath(), $"cadence-apply-{Guid.NewGuid():N}.ps1");

        string escapedStaging = EscapePowerShellSingleQuoted(Path.GetFullPath(stagingDir));
        string escapedInstall = EscapePowerShellSingleQuoted(Path.GetFullPath(installDir));
        string escapedTargetExe = EscapePowerShellSingleQuoted(Path.Combine(Path.GetFullPath(installDir), exeName));
        string escapedArgs = EscapePowerShellSingleQuoted(launchArgs);
        string escapedTempRoot = EscapePowerShellSingleQuoted(Path.GetDirectoryName(Path.GetFullPath(stagingDir)) ?? Path.GetFullPath(stagingDir));

        string script = $$"""
            $ErrorActionPreference = 'Stop'
            $targetPid = {{currentPid}}
            $deadline = (Get-Date).AddSeconds(30)
            while ((Get-Date) -lt $deadline) {
                $proc = Get-Process -Id $targetPid -ErrorAction SilentlyContinue
                if (-not $proc) { break }
                Start-Sleep -Milliseconds 250
            }
            Start-Sleep -Milliseconds 350

            $staging = '{{escapedStaging}}'
            $install = '{{escapedInstall}}'
            New-Item -ItemType Directory -Path $install -Force | Out-Null

            Get-ChildItem -LiteralPath $staging -File | ForEach-Object {
                $dest = Join-Path $install $_.Name
                for ($attempt = 0; $attempt -lt 10; $attempt++) {
                    try {
                        Copy-Item -LiteralPath $_.FullName -Destination $dest -Force
                        break
                    } catch {
                        if ($attempt -eq 9) { throw }
                        Start-Sleep -Milliseconds 300
                    }
                }
            }

            $exePath = '{{escapedTargetExe}}'
            $exeArgs = '{{escapedArgs}}'
            if ([string]::IsNullOrWhiteSpace($exeArgs)) {
                Start-Process -FilePath $exePath -WorkingDirectory $install
            } else {
                Start-Process -FilePath $exePath -ArgumentList $exeArgs -WorkingDirectory $install
            }

            Remove-Item -LiteralPath '{{escapedTempRoot}}' -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
            """;

        try
        {
            File.WriteAllText(scriptPath, script, new UTF8Encoding(false));
            string systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string psExe = Path.Combine(systemDir, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(psExe))
            {
                psExe = "powershell.exe";
            }

            var psi = new ProcessStartInfo
            {
                FileName = psExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);

            if (!_processLauncher(psi))
            {
                TryDeleteFile(scriptPath);
                error = "Could not start the update installer helper.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            TryDeleteFile(scriptPath);
            error = $"Failed to launch update installer: {ex.Message}";
            _logger.Error("Updater", error, ex);
            return false;
        }
    }

    private async Task<string> FetchTextAsync(string url, bool acceptJson, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !UpscalerDownloader.IsAllowedDownloadUri(uri))
        {
            throw new InvalidOperationException($"Blocked non-GitHub URL: '{url}'.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.UserAgent.ParseAdd($"Cadence/{FormatVersion(_currentVersion)}");
        if (acceptJson)
        {
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
        }

        using HttpResponseMessage resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.RequestMessage?.RequestUri is Uri finalUri && !UpscalerDownloader.IsAllowedDownloadUri(finalUri))
        {
            throw new InvalidOperationException($"Redirected to untrusted host: '{finalUri}'.");
        }

        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task DownloadFileAsync(
        string url,
        string destinationFilePath,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !UpscalerDownloader.IsAllowedDownloadUri(uri))
        {
            throw new InvalidOperationException($"Blocked download URL: '{url}'.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.UserAgent.ParseAdd($"Cadence/{FormatVersion(_currentVersion)}");

        using HttpResponseMessage resp = await _httpClient
            .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (resp.RequestMessage?.RequestUri is Uri finalUri && !UpscalerDownloader.IsAllowedDownloadUri(finalUri))
        {
            throw new InvalidOperationException($"Redirected to untrusted download host: '{finalUri}'.");
        }

        resp.EnsureSuccessStatusCode();

        long? totalBytes = resp.Content.Headers.ContentLength;
        long downloaded = 0;

        await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using FileStream dst = new(destinationFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        byte[] buffer = new byte[81920];
        int lastPct = 5;
        int read;
        while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            downloaded += read;
            if (totalBytes is > 0)
            {
                int pct = 5 + (int)Math.Round(Math.Clamp((double)downloaded / totalBytes.Value, 0.0, 1.0) * 70.0);
                if (pct > lastPct)
                {
                    lastPct = pct;
                    double mbDone = downloaded / (1024.0 * 1024.0);
                    double mbTotal = totalBytes.Value / (1024.0 * 1024.0);
                    progress?.Report(new UpdateDownloadProgress(pct, $"Downloading ({mbDone:0.0} / {mbTotal:0.0} MB)..."));
                }
            }
        }

        await dst.FlushAsync(ct).ConfigureAwait(false);
        if (downloaded == 0)
        {
            throw new InvalidDataException("Downloaded update archive was empty.");
        }
    }

    private static string FormatVersion(Version v) => $"v{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

    private static string EscapePowerShellSingleQuoted(string value) => value.Replace("'", "''");

    private static bool VerifyFileSha256(string filePath, string expectedHex)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        string actual = Convert.ToHexString(hash);
        return string.Equals(actual, expectedHex, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindNonEmptyFile(string rootDir, string fileName)
    {
        foreach (string path in Directory.EnumerateFiles(rootDir, fileName, SearchOption.AllDirectories))
        {
            try
            {
                if (new FileInfo(path).Length > 0)
                {
                    return path;
                }
            }
            catch
            {
                // Ignore unreadable entry.
            }
        }

        return null;
    }

    private static bool DefaultLaunchProcess(ProcessStartInfo psi) => Process.Start(psi) is not null;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }
}
