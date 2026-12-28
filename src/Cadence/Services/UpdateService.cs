using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cadence.Services.Interfaces;

namespace Cadence.Services;

public sealed class UpdateService : IUpdateService, IDisposable
{
    internal const string LatestReleaseApiUrl = "https://api.github.com/repos/SLVRHND-CMD/Cadence/releases/latest";

    private readonly IAppLogger _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Version _currentVersion;
    private readonly Func<ProcessStartInfo, bool> _processLauncher;
    private readonly string _tempRootDirectory;
    private bool _disposed;

    public UpdateService(
        IAppLogger? logger = null,
        HttpClient? httpClient = null,
        Version? currentVersion = null,
        Func<ProcessStartInfo, bool>? processLauncher = null,
        string? tempRootDirectory = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? SecureDownloadHelper.CreateDefaultHttpClient(TimeSpan.FromMinutes(5));
        _currentVersion = currentVersion ?? ResolveCurrentVersion();
        _processLauncher = processLauncher ?? DefaultLaunchProcess;
        _tempRootDirectory = string.IsNullOrWhiteSpace(tempRootDirectory) ? Path.GetTempPath() : tempRootDirectory;
    }

    internal static Version ResolveCurrentVersion() => AppVersionInfo.CurrentVersion;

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
        // Skip update prompts for 0.0.0 in-development builds so they don't downgrade to older v1.x releases.
        if (normalizedCurrent.Major == 0 && normalizedCurrent.Minor == 0 && normalizedCurrent.Build == 0)
        {
            return false;
        }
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

    internal static bool IsSafeAssetFileName(string? assetName)
    {
        if (string.IsNullOrWhiteSpace(assetName))
        {
            return false;
        }

        if (!string.Equals(assetName, assetName.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        if (assetName.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (assetName.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            return false;
        }

        if (assetName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        return string.Equals(Path.GetFileName(assetName), assetName, StringComparison.Ordinal);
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

        if (!IsSafeAssetFileName(update.AssetName))
        {
            return new UpdateApplyResult(false, string.Empty, "Update asset filename is unsafe and was blocked.");
        }

        if (string.IsNullOrWhiteSpace(update.Sha256SumsUrl))
        {
            return new UpdateApplyResult(false, string.Empty, "Update is missing SHA256SUMS.txt and was blocked for safety.");
        }

        string workRoot = Path.Combine(_tempRootDirectory, $"cadence-update-{Guid.NewGuid():N}");
        string workRootFull = Path.GetFullPath(workRoot);
        string workRootPrefix = workRootFull.EndsWith(Path.DirectorySeparatorChar)
            ? workRootFull
            : workRootFull + Path.DirectorySeparatorChar;
        string zipPath = Path.GetFullPath(Path.Combine(workRootFull, update.AssetName));
        if (!zipPath.StartsWith(workRootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateApplyResult(false, string.Empty, "Update asset path escapes staging directory and was blocked.");
        }

        string payloadDir = Path.Combine(workRootFull, "payload");

        try
        {
            Directory.CreateDirectory(workRoot);
            progress?.Report(new UpdateDownloadProgress(5, $"Downloading {update.LatestVersion}..."));
            await DownloadFileAsync(update.DownloadUrl, zipPath, progress, cancellationToken).ConfigureAwait(false);

            progress?.Report(new UpdateDownloadProgress(80, "Verifying SHA-256 checksum..."));
            string shaText = await FetchTextAsync(update.Sha256SumsUrl, acceptJson: false, cancellationToken).ConfigureAwait(false);
            string? expectedHash = SecureDownloadHelper.ParseChecksumForFile(shaText, update.AssetName);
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
            SecureDownloadHelper.ExtractZipSafely(zipPath, payloadDir);

            string? cadenceExe = FindNonEmptyFile(payloadDir, "Cadence.exe");
            string? legacyExe = FindNonEmptyFile(payloadDir, "ConsoleModePro.exe");
            string? hookDll = FindNonEmptyFile(payloadDir, NativeEngineService.HookDllFileName)
                ?? FindNonEmptyFile(payloadDir, "ConsoleModePro.Hook.x64.dll");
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

    internal static string? ResolveValidatedCleanupRoot(string stagingDir, string tempRoot)
    {
        if (string.IsNullOrWhiteSpace(stagingDir) || string.IsNullOrWhiteSpace(tempRoot))
        {
            return null;
        }

        string fullStaging = Path.GetFullPath(stagingDir);
        string fullTemp = Path.GetFullPath(tempRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string tempPrefix = fullTemp + Path.DirectorySeparatorChar;
        if (!fullStaging.StartsWith(tempPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string relative = fullStaging[tempPrefix.Length..];
        int sepIdx = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        string topFolder = sepIdx >= 0 ? relative[..sepIdx] : relative;
        if (!topFolder.StartsWith("cadence-update-", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Path.Combine(fullTemp, topFolder);
    }

    private static readonly Regex VersionedInstallFolderRegex = new(
        @"^Cadence-v\d+\.\d+\.\d+(?:-[A-Za-z0-9.]+)?(?<suffix>-win-x64)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string? ResolveRenamedVersionedInstallDir(string installDir, string? targetVersionTag)
    {
        if (string.IsNullOrWhiteSpace(installDir) || string.IsNullOrWhiteSpace(targetVersionTag))
        {
            return null;
        }

        if (!TryParseSemVer(targetVersionTag, out Version parsed))
        {
            return null;
        }

        string fullInstall = Path.GetFullPath(installDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string leafName = Path.GetFileName(fullInstall);
        if (string.IsNullOrWhiteSpace(leafName))
        {
            return null;
        }

        Match match = VersionedInstallFolderRegex.Match(leafName);
        if (!match.Success)
        {
            return null;
        }

        string? parent = Path.GetDirectoryName(fullInstall);
        if (string.IsNullOrWhiteSpace(parent))
        {
            return null;
        }

        string suffix = match.Groups["suffix"].Value;
        string newLeafName = $"Cadence-{FormatVersion(parsed)}{suffix}";
        string newFullPath = Path.Combine(parent, newLeafName);

        return string.Equals(fullInstall, newFullPath, StringComparison.OrdinalIgnoreCase)
            ? null
            : newFullPath;
    }

    internal static string BuildUpdaterScript(
        string stagingDir,
        string installDir,
        string targetExePath,
        string launchArgs,
        int currentPid,
        string? cleanupRoot,
        string? renamedInstallDir = null)
    {
        string normalizedInstall = Path.GetFullPath(installDir);
        string? installRoot = Path.GetPathRoot(normalizedInstall);
        if (!string.Equals(normalizedInstall, installRoot, StringComparison.OrdinalIgnoreCase))
        {
            normalizedInstall = normalizedInstall.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        string escapedStaging = EscapePowerShellSingleQuoted(Path.GetFullPath(stagingDir));
        string escapedInstall = EscapePowerShellSingleQuoted(normalizedInstall);
        string escapedTargetExe = EscapePowerShellSingleQuoted(Path.GetFullPath(targetExePath));
        string escapedArgs = EscapePowerShellSingleQuoted(launchArgs);
        string escapedExeLeaf = EscapePowerShellSingleQuoted(Path.GetFileName(targetExePath));
        string renameBlock = string.IsNullOrWhiteSpace(renamedInstallDir)
            ? string.Empty
            : $$"""
              $renamedInstall = '{{EscapePowerShellSingleQuoted(Path.GetFullPath(renamedInstallDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}}'
              if (-not (Test-Path -LiteralPath $renamedInstall)) {
                  try {
                      Set-Location -LiteralPath ([System.IO.Path]::GetTempPath())
                      Move-Item -LiteralPath $install -Destination $renamedInstall -Force
                      $install = $renamedInstall
                      $exePath = Join-Path $renamedInstall '{{escapedExeLeaf}}'
                  } catch {
                      # Keep original folder if locked by another process (e.g. Explorer).
                  }
              }
              """;
        string cleanupBlock = string.IsNullOrWhiteSpace(cleanupRoot)
            ? string.Empty
            : $"Remove-Item -LiteralPath '{EscapePowerShellSingleQuoted(Path.GetFullPath(cleanupRoot))}' -Recurse -Force -ErrorAction SilentlyContinue";

        return $$"""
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

            $stagingFull = [System.IO.Path]::GetFullPath($staging).TrimEnd('\', '/') + '\'
            $stagedFiles = @(Get-ChildItem -LiteralPath $staging -File -Recurse)
            $stagedNew = New-Object System.Collections.Generic.List[hashtable]
            $backups = New-Object System.Collections.Generic.List[hashtable]

            try {
                # Phase 1: Stage all files recursively to *.new in the install folder.
                foreach ($file in $stagedFiles) {
                    $rel = $file.FullName.Substring($stagingFull.Length)
                    $dest = Join-Path $install $rel
                    $destDir = Split-Path -Parent $dest
                    if (-not [string]::IsNullOrWhiteSpace($destDir)) {
                        New-Item -ItemType Directory -Path $destDir -Force | Out-Null
                    }
                    $newPath = "$dest.new"
                    Copy-Item -LiteralPath $file.FullName -Destination $newPath -Force
                    $stagedNew.Add(@{ Dest = $dest; NewPath = $newPath; OldPath = "$dest.old" })
                }

                # Phase 2: Move existing files to *.old and promote *.new -> target atomically.
                foreach ($entry in $stagedNew) {
                    $hadExisting = Test-Path -LiteralPath $entry.Dest
                    if ($hadExisting) {
                        for ($attempt = 0; $attempt -lt 10; $attempt++) {
                            try {
                                Move-Item -LiteralPath $entry.Dest -Destination $entry.OldPath -Force
                                break
                            } catch {
                                if ($attempt -eq 9) { throw }
                                Start-Sleep -Milliseconds 300
                            }
                        }
                    }
                    Move-Item -LiteralPath $entry.NewPath -Destination $entry.Dest -Force
                    $backups.Add(@{ Dest = $entry.Dest; OldPath = $entry.OldPath; HadExisting = $hadExisting })
                }
            } catch {
                # Roll back promoted files and clean up any leftover *.new files.
                for ($i = $backups.Count - 1; $i -ge 0; $i--) {
                    $b = $backups[$i]
                    if ($b.HadExisting -and (Test-Path -LiteralPath $b.OldPath)) {
                        Move-Item -LiteralPath $b.OldPath -Destination $b.Dest -Force -ErrorAction SilentlyContinue
                    } elseif (-not $b.HadExisting -and (Test-Path -LiteralPath $b.Dest)) {
                        Remove-Item -LiteralPath $b.Dest -Force -ErrorAction SilentlyContinue
                    }
                }
                foreach ($entry in $stagedNew) {
                    if (Test-Path -LiteralPath $entry.NewPath) {
                        Remove-Item -LiteralPath $entry.NewPath -Force -ErrorAction SilentlyContinue
                    }
                }
                throw
            }

            foreach ($b in $backups) {
                if ($b.HadExisting -and (Test-Path -LiteralPath $b.OldPath)) {
                    Remove-Item -LiteralPath $b.OldPath -Force -ErrorAction SilentlyContinue
                }
            }

            if (Test-Path -LiteralPath (Join-Path $install 'Cadence.Hook.x64.dll')) {
                Remove-Item -LiteralPath (Join-Path $install 'ConsoleModePro.Hook.x64.dll') -Force -ErrorAction SilentlyContinue
            }
            if (Test-Path -LiteralPath (Join-Path $install 'Cadence.Drivers.x64.dll')) {
                Remove-Item -LiteralPath (Join-Path $install 'ConsoleModePro.Drivers.x64.dll') -Force -ErrorAction SilentlyContinue
            }

            $exePath = '{{escapedTargetExe}}'
            {{renameBlock}}
            $exeArgs = '{{escapedArgs}}'
            if ([string]::IsNullOrWhiteSpace($exeArgs)) {
                Start-Process -FilePath $exePath -WorkingDirectory $install
            } else {
                Start-Process -FilePath $exePath -ArgumentList $exeArgs -WorkingDirectory $install
            }

            {{cleanupBlock}}
            Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
            """;
    }

    public bool LaunchStagedUpdateAndRequestExit(
        string stagingDir,
        string installDir,
        int currentPid,
        bool restartMinimizedToTray,
        out string error,
        string? targetVersionTag = null)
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
        string scriptPath = Path.Combine(_tempRootDirectory, $"cadence-apply-{Guid.NewGuid():N}.ps1");

        string? cleanupRoot = ResolveValidatedCleanupRoot(stagingDir, _tempRootDirectory);
        string? renamedInstallDir = ResolveRenamedVersionedInstallDir(installDir, targetVersionTag);
        string script = BuildUpdaterScript(
            stagingDir,
            installDir,
            Path.Combine(Path.GetFullPath(installDir), exeName),
            launchArgs,
            currentPid,
            cleanupRoot,
            renamedInstallDir);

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
                WorkingDirectory = _tempRootDirectory,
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
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !SecureDownloadHelper.IsAllowedDownloadUri(uri))
        {
            throw new InvalidOperationException($"Blocked non-GitHub URL: '{url}'.");
        }

        using HttpResponseMessage resp = await SecureDownloadHelper.SendWithValidatedRedirectsAsync(
            _httpClient,
            uri,
            $"Cadence/{FormatSemVer(_currentVersion)}",
            acceptJson,
            HttpCompletionOption.ResponseContentRead,
            ct).ConfigureAwait(false);

        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task DownloadFileAsync(
        string url,
        string destinationFilePath,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !SecureDownloadHelper.IsAllowedDownloadUri(uri))
        {
            throw new InvalidOperationException($"Blocked download URL: '{url}'.");
        }

        using HttpResponseMessage resp = await SecureDownloadHelper.SendWithValidatedRedirectsAsync(
            _httpClient,
            uri,
            $"Cadence/{FormatSemVer(_currentVersion)}",
            acceptJson: false,
            HttpCompletionOption.ResponseHeadersRead,
            ct).ConfigureAwait(false);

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

    private static string FormatSemVer(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

    private static string FormatVersion(Version v) => $"v{FormatSemVer(v)}";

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

    private static bool DefaultLaunchProcess(ProcessStartInfo psi)
    {
        using Process? proc = Process.Start(psi);
        return proc is not null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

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
