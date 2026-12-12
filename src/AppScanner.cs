using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ClearVestige
{
    public static class AppScanner
    {
        private const string UninstallSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        public static List<InstalledApp> ScanInstalledApps(bool includeSystemComponents = false, bool includeStoreApps = false)
        {
            var results = new List<InstalledApp>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. HKLM 64-bit
            ScanRegistryView(RegistryHive.LocalMachine, RegistryView.Registry64, AppScope.System64, "Système (64-bit)", includeSystemComponents, results, seenKeys);

            // 2. HKLM 32-bit (WOW6432Node)
            ScanRegistryView(RegistryHive.LocalMachine, RegistryView.Registry32, AppScope.System32, "Système (32-bit)", includeSystemComponents, results, seenKeys);

            // 3. HKCU (Utilisateur actuel)
            ScanRegistryView(RegistryHive.CurrentUser, RegistryView.Registry64, AppScope.CurrentUser, "Utilisateur", includeSystemComponents, results, seenKeys);
            ScanRegistryView(RegistryHive.CurrentUser, RegistryView.Registry32, AppScope.CurrentUser, "Utilisateur", includeSystemComponents, results, seenKeys);

            // 4. Optionnel : Applications Windows Store (AppX)
            if (includeStoreApps)
            {
                ScanWindowsStoreApps(results, seenKeys, includeSystemComponents);
            }

            // Déduplication intelligente par DisplayName + DisplayVersion + Scope si nécessaire
            return results
                .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        private static void ScanRegistryView(
            RegistryHive hive,
            RegistryView view,
            AppScope scope,
            string scopeLabel,
            bool includeSystemComponents,
            List<InstalledApp> results,
            HashSet<string> seenKeys)
        {
            try
            {
                using (var baseKey = RegistryKey.OpenBaseKey(hive, view))
                using (var uninstallKey = baseKey.OpenSubKey(UninstallSubKey, false))
                {
                    if (uninstallKey == null) return;

                    foreach (var subKeyName in uninstallKey.GetSubKeyNames())
                    {
                        try
                        {
                            using (var appKey = uninstallKey.OpenSubKey(subKeyName, false))
                            {
                                if (appKey == null) continue;

                                string displayName = GetRegString(appKey, "DisplayName");
                                if (string.IsNullOrWhiteSpace(displayName)) continue;

                                // Filtrer les composants système cachés sauf si demandé
                                int systemComponent = GetRegInt(appKey, "SystemComponent");
                                int noRemove = GetRegInt(appKey, "NoRemove");
                                if (!includeSystemComponents && systemComponent == 1) continue;

                                string releaseType = GetRegString(appKey, "ReleaseType");
                                string parentKeyName = GetRegString(appKey, "ParentKeyName");
                                if (!includeSystemComponents &&
                                    (!string.IsNullOrEmpty(parentKeyName) ||
                                     string.Equals(releaseType, "Security Update", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(releaseType, "Update Rollup", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(releaseType, "Hotfix", StringComparison.OrdinalIgnoreCase)))
                                {
                                    continue;
                                }

                                string uninstallString = GetRegString(appKey, "UninstallString");
                                string quietUninstallString = GetRegString(appKey, "QuietUninstallString");
                                if (string.IsNullOrWhiteSpace(uninstallString) && string.IsNullOrWhiteSpace(quietUninstallString))
                                {
                                    continue;
                                }

                                // Éviter les doublons entre vues 64/32 sur HKCU
                                string uniqueId = string.Format("{0}:{1}:{2}", hive, subKeyName, displayName);
                                if (seenKeys.Contains(uniqueId)) continue;
                                seenKeys.Add(uniqueId);

                                string publisher = GetRegString(appKey, "Publisher");
                                string version = GetRegString(appKey, "DisplayVersion");
                                string installDateRaw = GetRegString(appKey, "InstallDate");
                                string installLocation = CleanDirectoryPath(GetRegString(appKey, "InstallLocation"));
                                string displayIcon = GetRegString(appKey, "DisplayIcon");
                                int windowsInstaller = GetRegInt(appKey, "WindowsInstaller");

                                // Inférer le dossier d'installation s'il n'est pas renseigné
                                if (string.IsNullOrWhiteSpace(installLocation))
                                {
                                    installLocation = InferInstallLocation(displayIcon, uninstallString);
                                }

                                // Taille estimée (en Ko dans le registre)
                                long sizeBytes = 0;
                                int estimatedSizeKb = GetRegInt(appKey, "EstimatedSize");
                                if (estimatedSizeKb > 0)
                                {
                                    sizeBytes = (long)estimatedSizeKb * 1024L;
                                }
                                else if (!string.IsNullOrWhiteSpace(installLocation) && Directory.Exists(installLocation))
                                {
                                    sizeBytes = FastCalculateDirectorySize(installLocation, 2);
                                }

                                // Date d'installation
                                DateTime? parsedDate = ParseInstallDate(installDateRaw, installLocation);
                                string formattedDate = parsedDate.HasValue
                                    ? parsedDate.Value.ToString("dd/MM/yyyy")
                                    : "—";

                                string hivePrefix = hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
                                string regPathDisplay = (hive == RegistryHive.LocalMachine && view == RegistryView.Registry32)
                                    ? @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\" + subKeyName
                                    : hivePrefix + @"\" + UninstallSubKey + @"\" + subKeyName;

                                bool isSysComp = (systemComponent == 1);
                                bool isNoRem = (noRemove == 1);
                                string effectiveScopeLabel = scopeLabel;
                                if (isNoRem)
                                    effectiveScopeLabel = scopeLabel + " (Protégé)";
                                else if (isSysComp)
                                    effectiveScopeLabel = scopeLabel + " (Système)";

                                var app = new InstalledApp
                                {
                                    Id = uniqueId,
                                    DisplayName = displayName.Trim(),
                                    Publisher = string.IsNullOrWhiteSpace(publisher) ? "Inconnu" : publisher.Trim(),
                                    DisplayVersion = string.IsNullOrWhiteSpace(version) ? "—" : version.Trim(),
                                    InstallDateRaw = installDateRaw,
                                    InstallDateParsed = parsedDate,
                                    InstallDateFormatted = formattedDate,
                                    SizeBytes = sizeBytes,
                                    SizeFormatted = FormatUtils.FormatBytes(sizeBytes),
                                    InstallLocation = installLocation ?? "",
                                    UninstallString = uninstallString ?? "",
                                    QuietUninstallString = quietUninstallString ?? "",
                                    DisplayIcon = displayIcon ?? "",
                                    RegistryKeyPath = regPathDisplay,
                                    RegistrySubKeyName = subKeyName,
                                    IsHiveLocalMachine = (hive == RegistryHive.LocalMachine),
                                    Is64BitView = (view == RegistryView.Registry64),
                                    IsWindowsInstaller = (windowsInstaller == 1) ||
                                        (uninstallString != null && uninstallString.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) >= 0),
                                    IsSystemComponent = isSysComp,
                                    IsNoRemove = isNoRem,
                                    Scope = scope,
                                    ScopeLabel = effectiveScopeLabel
                                };

                                results.Add(app);
                            }
                        }
                        catch
                        {
                            // Ignorer une sous-clé inaccessible
                        }
                    }
                }
            }
            catch
            {
                // Ignorer si la ruche est inaccessible
            }
        }

        private class StorePackageRecord
        {
            public string PackageFullName;
            public string ShortName;
            public string Version;
            public string InstallLocation;
            public string RawDisplayName;
            public string PackageFamilyName;
            public string Publisher;
            public bool NonRemovable;
            public bool IsFramework;
            public bool IsResourcePackage;
            public bool FromLivePackageManager;
        }

        private static void ScanWindowsStoreApps(List<InstalledApp> results, HashSet<string> seenKeys, bool includeSystemComponents)
        {
            const string appxKeyPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

            // 1. Charger les métadonnées rapides (DisplayName / PackageRootFolder) depuis le Registre HKCU
            var regMeta = new Dictionary<string, StorePackageRecord>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
                using (var packagesKey = baseKey.OpenSubKey(appxKeyPath, false))
                {
                    if (packagesKey != null)
                    {
                        foreach (var pkgFullName in packagesKey.GetSubKeyNames())
                        {
                            try
                            {
                                using (var pkgKey = packagesKey.OpenSubKey(pkgFullName, false))
                                {
                                    if (pkgKey == null) continue;
                                    string[] parts = pkgFullName.Split('_');
                                    string shortName = parts.Length > 0 ? parts[0] : pkgFullName;
                                    string version = parts.Length > 1 ? parts[1] : "—";
                                    string familyName = (parts.Length >= 5) ? (shortName + "_" + parts[parts.Length - 1]) : "";

                                    regMeta[pkgFullName] = new StorePackageRecord
                                    {
                                        PackageFullName = pkgFullName,
                                        ShortName = shortName,
                                        Version = version,
                                        InstallLocation = GetRegString(pkgKey, "PackageRootFolder") ?? "",
                                        RawDisplayName = GetRegString(pkgKey, "DisplayName") ?? "",
                                        PackageFamilyName = familyName,
                                        Publisher = "Microsoft Store / AppX"
                                    };
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            // 2. Source prioritaire : Windows PackageManager officiel via PowerShell Get-AppxPackage
            //    (donne la vérité exacte sur NonRemovable, IsFramework, IsResourcePackage et les paquets réellement installés)
            var liveRecords = QueryLiveAppxPackages(regMeta);

            IEnumerable<StorePackageRecord> sourceRecords;
            if (liveRecords != null && liveRecords.Count > 0)
            {
                sourceRecords = liveRecords;
            }
            else
            {
                // Fallback Registre (ex: environnement restreint) : dédupliquer par ShortName en gardant la version la plus récente
                var bestByShortName = new Dictionary<string, StorePackageRecord>(StringComparer.OrdinalIgnoreCase);
                foreach (var rec in regMeta.Values)
                {
                    if (string.Equals(rec.Version, "0.0.0.0", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!string.IsNullOrWhiteSpace(rec.InstallLocation) && !Directory.Exists(rec.InstallLocation))
                        continue;

                    StorePackageRecord existing;
                    if (!bestByShortName.TryGetValue(rec.ShortName, out existing) ||
                        CompareVersionStrings(rec.Version, existing.Version) > 0)
                    {
                        bestByShortName[rec.ShortName] = rec;
                    }
                }
                sourceRecords = bestByShortName.Values;
            }

            foreach (var rec in sourceRecords)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(rec.PackageFullName) || string.IsNullOrWhiteSpace(rec.ShortName))
                        continue;

                    if (rec.IsFramework || rec.IsResourcePackage || IsTechnicalAppxFramework(rec.ShortName))
                        continue;

                    string root = (rec.InstallLocation ?? "").Trim();

                    // Ignorer les enregistrements MSIX "sparse / external" d'applications Win32 déjà gérées dans le Registre Uninstall
                    // (ex: Microsoft.MicrosoftEdge.Stable -> C:\Program Files (x86)\Microsoft\Edge\Application, Office, VS Code)
                    // Car Remove-AppxPackage échoue systématiquement sur ces stubs Win32 !
                    if (IsSparseExternalWin32Package(rec.ShortName, root))
                        continue;

                    bool isWindowsSystemAppPath = IsWindowsSystemAppLocation(root);
                    bool isProtectedCore = rec.NonRemovable || isWindowsSystemAppPath || IsProtectedCoreAppxName(rec.ShortName);

                    // Par défaut, masquer les composants cœur Windows non supprimables (SystemApps / NonRemovable)
                    // sauf si l'utilisateur a explicitement coché "Inclure composants système"
                    if (isProtectedCore && !includeSystemComponents)
                        continue;

                    string uniqueId = "Store:" + rec.PackageFullName;
                    if (seenKeys.Contains(uniqueId)) continue;
                    seenKeys.Add(uniqueId);

                    string friendlyName = ResolveStoreDisplayName(rec.RawDisplayName, rec.ShortName, rec.PackageFullName, root);

                    long sizeBytes = 0;
                    if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
                    {
                        sizeBytes = FastCalculateDirectorySize(root, 1);
                    }

                    string publisherDisplay = NormalizeAppxPublisher(rec.Publisher);
                    string scopeLabel = isProtectedCore
                        ? "Microsoft Store (Protégé)"
                        : "Microsoft Store";

                    results.Add(new InstalledApp
                    {
                        Id = uniqueId,
                        DisplayName = friendlyName + " (Store)",
                        Publisher = publisherDisplay,
                        DisplayVersion = string.IsNullOrWhiteSpace(rec.Version) ? "—" : rec.Version,
                        InstallDateFormatted = "—",
                        SizeBytes = sizeBytes,
                        SizeFormatted = FormatUtils.FormatBytes(sizeBytes),
                        InstallLocation = root,
                        UninstallString = string.Format("powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"Remove-AppxPackage -Package '{0}'\"", rec.PackageFullName),
                        QuietUninstallString = string.Format("powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"Remove-AppxPackage -Package '{0}'\"", rec.PackageFullName),
                        RegistryKeyPath = @"HKCU\" + appxKeyPath + @"\" + rec.PackageFullName,
                        RegistrySubKeyName = rec.PackageFullName,
                        PackageFullName = rec.PackageFullName,
                        PackageFamilyName = rec.PackageFamilyName ?? "",
                        PackageShortName = rec.ShortName,
                        IsHiveLocalMachine = false,
                        Is64BitView = true,
                        IsWindowsInstaller = false,
                        IsSystemComponent = isProtectedCore,
                        IsNoRemove = isProtectedCore,
                        Scope = AppScope.WindowsStore,
                        ScopeLabel = scopeLabel
                    });
                }
                catch { }
            }
        }

        private static List<StorePackageRecord> QueryLiveAppxPackages(Dictionary<string, StorePackageRecord> regMeta)
        {
            var list = new List<StorePackageRecord>();
            try
            {
                string psScript =
                    "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
                    "$t = [char]9; " +
                    "Get-AppxPackage -ErrorAction Stop | Where-Object { -not $_.IsFramework -and -not $_.IsResourcePackage } | ForEach-Object { " +
                    "$fn = [string]$_.PackageFullName; $n = [string]$_.Name; $v = [string]$_.Version; $loc = [string]$_.InstallLocation; " +
                    "$nr = [string]$_.NonRemovable; $pf = [string]$_.PackageFamilyName; $pub = [string]$_.Publisher; " +
                    "Write-Output ($fn + $t + $n + $t + $v + $t + $loc + $t + $nr + $t + $pf + $t + $pub) }";

                string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + encoded,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                using (var proc = Process.Start(psi))
                {
                    if (proc == null) return null;
                    string stdout = "";
                    string stderr = "";
                    var outTask = System.Threading.Tasks.Task.Run(() => { stdout = proc.StandardOutput.ReadToEnd(); });
                    var errTask = System.Threading.Tasks.Task.Run(() => { stderr = proc.StandardError.ReadToEnd(); });

                    if (!proc.WaitForExit(12000))
                    {
                        try { proc.Kill(); } catch { }
                        return null;
                    }
                    System.Threading.Tasks.Task.WaitAll(new[] { outTask, errTask }, 2000);

                    if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                        return null;

                    using (var reader = new StringReader(stdout))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (string.IsNullOrWhiteSpace(line)) continue;
                            string[] cols = line.Split('\t');
                            if (cols.Length < 5) continue;

                            string fullName = cols[0].Trim();
                            string shortName = cols[1].Trim();
                            string version = cols[2].Trim();
                            string installLoc = cols[3].Trim();
                            bool nonRemovable = string.Equals(cols[4].Trim(), "True", StringComparison.OrdinalIgnoreCase);
                            string familyName = cols.Length > 5 ? cols[5].Trim() : "";
                            string publisher = cols.Length > 6 ? cols[6].Trim() : "";

                            string rawDisp = "";
                            StorePackageRecord regRec;
                            if (regMeta != null && regMeta.TryGetValue(fullName, out regRec))
                            {
                                rawDisp = regRec.RawDisplayName;
                                if (string.IsNullOrWhiteSpace(installLoc))
                                    installLoc = regRec.InstallLocation;
                            }

                            list.Add(new StorePackageRecord
                            {
                                PackageFullName = fullName,
                                ShortName = shortName,
                                Version = version,
                                InstallLocation = installLoc,
                                RawDisplayName = rawDisp,
                                PackageFamilyName = familyName,
                                Publisher = publisher,
                                NonRemovable = nonRemovable,
                                IsFramework = false,
                                IsResourcePackage = false,
                                FromLivePackageManager = true
                            });
                        }
                    }
                }
            }
            catch
            {
                return null;
            }
            return list;
        }

        public static bool IsTechnicalAppxFramework(string shortName)
        {
            if (string.IsNullOrWhiteSpace(shortName)) return true;
            string[] prefixes = new[]
            {
                "Microsoft.UI.Xaml",
                "Microsoft.VCLibs",
                "Microsoft.NET.Native",
                "Microsoft.WindowsAppRuntime",
                "Microsoft.Services.Store.Engagement",
                "Microsoft.DirectX",
                "Microsoft.Advertising",
                "Microsoft.WinJS",
                "Microsoft.Winget.Source",
                "Microsoft.WidgetsPlatformRuntime"
            };
            foreach (var p in prefixes)
            {
                if (shortName.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static bool IsWindowsSystemAppLocation(string installLocation)
        {
            if (string.IsNullOrWhiteSpace(installLocation)) return false;
            return installLocation.IndexOf(@"\SystemApps\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   installLocation.IndexOf(@"\ImmersiveControlPanel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   installLocation.IndexOf(@"\System32\", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsSparseExternalWin32Package(string shortName, string installLocation)
        {
            if (!string.IsNullOrWhiteSpace(shortName))
            {
                if (shortName.StartsWith("Microsoft.MicrosoftEdge.", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(shortName, "Microsoft.MicrosoftEdge", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(shortName, "aimgr", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(shortName, "Microsoft.Office.ActionsServer", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(shortName, "Microsoft.OfficePushNotificationUtility", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(installLocation))
            {
                bool inWindowsApps = installLocation.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) >= 0;
                bool inSystemApps = IsWindowsSystemAppLocation(installLocation);
                // Si le package pointe vers un dossier Win32 classique (Program Files\Microsoft Office, Edge\Application, Local\Programs\...)
                if (!inWindowsApps && !inSystemApps)
                    return true;
            }

            return false;
        }

        public static bool IsProtectedCoreAppxName(string shortName)
        {
            if (string.IsNullOrWhiteSpace(shortName)) return false;
            string[] protectedExactOrPrefix = new[]
            {
                "Microsoft.SecHealthUI",
                "Microsoft.Windows.SecHealthUI",
                "Microsoft.WindowsStore",
                "Microsoft.StorePurchaseApp",
                "Microsoft.DesktopAppInstaller",
                "Microsoft.ApplicationCompatibilityEnhancements",
                "Microsoft.StartExperiencesApp",
                "Microsoft.LanguageExperiencePack",
                "Microsoft.AAD.BrokerPlugin",
                "Microsoft.AccountsControl",
                "Microsoft.AsyncTextService",
                "Microsoft.BioEnrollment",
                "Microsoft.CredDialogHost",
                "Microsoft.ECApp",
                "Microsoft.LockApp",
                "Microsoft.Win32WebViewHost",
                "Microsoft.Windows.Apprep.ChxApp",
                "Microsoft.Windows.AssignedAccessLockApp",
                "Microsoft.Windows.CallingShellApp",
                "Microsoft.Windows.CapturePicker",
                "Microsoft.Windows.CloudExperienceHost",
                "Microsoft.Windows.ContentDeliveryManager",
                "Microsoft.Windows.NarratorQuickStart",
                "Microsoft.Windows.OOBENetworkCaptivePortal",
                "Microsoft.Windows.OOBENetworkConnectionFlow",
                "Microsoft.Windows.ParentalControls",
                "Microsoft.Windows.PeopleExperienceHost",
                "Microsoft.Windows.PinningConfirmationDialog",
                "Microsoft.Windows.PrintQueueActionCenter",
                "Microsoft.Windows.Search",
                "Microsoft.Windows.ShellExperienceHost",
                "Microsoft.Windows.StartMenuExperienceHost",
                "Microsoft.Windows.XGpuEjectDialog",
                "MicrosoftWindows.Client.",
                "MicrosoftWindows.UndockedDevKit",
                "Microsoft.XboxGameCallableUI",
                "Microsoft.MicrosoftEdgeDevToolsClient",
                "NcsiUwpApp",
                "Windows.CBSPreview",
                "windows.immersivecontrolpanel",
                "Windows.PrintDialog"
            };
            foreach (var p in protectedExactOrPrefix)
            {
                if (p.EndsWith(".") || string.Equals(p, "Microsoft.LanguageExperiencePack", StringComparison.OrdinalIgnoreCase))
                {
                    if (shortName.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                else if (string.Equals(shortName, p, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static string ResolveStoreDisplayName(string rawDisplayName, string shortName, string pkgFullName, string installLocation)
        {
            string raw = (rawDisplayName ?? "").Trim();

            // 1. Si le nom est déjà en clair (ni @{...} ni ms-resource:...)
            if (!string.IsNullOrWhiteSpace(raw) &&
                !raw.StartsWith("@{", StringComparison.OrdinalIgnoreCase) &&
                raw.IndexOf("ms-resource:", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return raw;
            }

            // 2. Essayer de résoudre la ressource localisée Windows via shlwapi.dll (SHLoadIndirectString)
            if (!string.IsNullOrWhiteSpace(raw))
            {
                if (raw.StartsWith("@{", StringComparison.OrdinalIgnoreCase))
                {
                    string resolved = TryLoadIndirectResourceString(raw);
                    if (!string.IsNullOrWhiteSpace(resolved) &&
                        !resolved.StartsWith("@{", StringComparison.OrdinalIgnoreCase) &&
                        resolved.IndexOf("ms-resource:", StringComparison.OrdinalIgnoreCase) < 0)
                        return resolved;
                }
                else if (raw.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pkgFullName))
                {
                    string resPart = raw.Substring("ms-resource:".Length).TrimStart('/');
                    var candidates = new List<string>();
                    if (resPart.IndexOf('/') >= 0)
                    {
                        candidates.Add(string.Format("@{{{0}?ms-resource://{1}/{2}}}", pkgFullName, shortName, resPart));
                        if (!resPart.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase))
                            candidates.Add(string.Format("@{{{0}?ms-resource://{1}/Resources/{2}}}", pkgFullName, shortName, resPart));
                        if (resPart.StartsWith(shortName + "/", StringComparison.OrdinalIgnoreCase))
                            candidates.Add(string.Format("@{{{0}?ms-resource://{1}}}", pkgFullName, resPart));
                    }
                    else
                    {
                        candidates.Add(string.Format("@{{{0}?ms-resource://{1}/Resources/{2}}}", pkgFullName, shortName, resPart));
                        candidates.Add(string.Format("@{{{0}?ms-resource://{1}/{2}}}", pkgFullName, shortName, resPart));
                    }

                    foreach (var cand in candidates)
                    {
                        string resolved = TryLoadIndirectResourceString(cand);
                        if (!string.IsNullOrWhiteSpace(resolved) &&
                            !resolved.StartsWith("@{", StringComparison.OrdinalIgnoreCase) &&
                            resolved.IndexOf("ms-resource:", StringComparison.OrdinalIgnoreCase) < 0)
                            return resolved;
                    }
                }
            }

            // 3. Essayer aussi AppxManifest.xml si le DisplayName du Registre était vide
            if (string.IsNullOrWhiteSpace(raw) && !string.IsNullOrWhiteSpace(installLocation))
            {
                try
                {
                    string manifestPath = Path.Combine(installLocation, "AppxManifest.xml");
                    if (File.Exists(manifestPath))
                    {
                        string content = File.ReadAllText(manifestPath);
                        var m = Regex.Match(content, @"<DisplayName>\s*([^<]+?)\s*</DisplayName>", RegexOptions.IgnoreCase);
                        if (m.Success)
                        {
                            string manifestDisp = m.Groups[1].Value.Trim();
                            if (!string.IsNullOrWhiteSpace(manifestDisp) &&
                                !manifestDisp.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) &&
                                !manifestDisp.StartsWith("@{", StringComparison.OrdinalIgnoreCase))
                            {
                                return manifestDisp;
                            }
                        }
                    }
                }
                catch { }
            }

            // 4. Fallback propre et lisible depuis le ShortName du package (jamais de "ms-resource:...")
            return FormatFriendlyPackageName(shortName);
        }

        private static string TryLoadIndirectResourceString(string resourceSpec)
        {
            if (string.IsNullOrWhiteSpace(resourceSpec)) return null;
            try
            {
                var sb = new StringBuilder(512);
                int hr = SHLoadIndirectString(resourceSpec, sb, sb.Capacity, IntPtr.Zero);
                if (hr == 0)
                {
                    string res = sb.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(res))
                        return res;
                }
            }
            catch { }
            return null;
        }

        private static string FormatFriendlyPackageName(string shortName)
        {
            if (string.IsNullOrWhiteSpace(shortName)) return "Application Store";
            string s = shortName.Trim();

            // Retirer les préfixes techniques courants (Microsoft., MicrosoftCorporationII., préfixes hex OEM)
            s = Regex.Replace(s, @"^[0-9A-Fa-f]{6,}\.", "");
            if (s.StartsWith("MicrosoftCorporationII.", StringComparison.OrdinalIgnoreCase))
                s = s.Substring("MicrosoftCorporationII.".Length);
            else if (s.StartsWith("MicrosoftWindows.", StringComparison.OrdinalIgnoreCase))
                s = "Windows " + s.Substring("MicrosoftWindows.".Length);
            else if (s.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase))
                s = s.Substring("Microsoft.".Length);

            // Si "Vendor.Product" avec répétition (ex: "Clipchamp.Clipchamp"), garder "Clipchamp"
            string[] dotParts = s.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
            if (dotParts.Length == 2 && string.Equals(dotParts[0], dotParts[1], StringComparison.OrdinalIgnoreCase))
            {
                s = dotParts[0];
            }
            else if (dotParts.Length > 1)
            {
                s = string.Join(" ", dotParts);
            }

            // Espacer le CamelCase (ex: "WindowsCalculator" -> "Windows Calculator")
            s = Regex.Replace(s, @"([a-z])([A-Z])", "$1 $2");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return string.IsNullOrWhiteSpace(s) ? shortName : s;
        }

        private static string NormalizeAppxPublisher(string rawPublisher)
        {
            if (string.IsNullOrWhiteSpace(rawPublisher)) return "Microsoft Store / AppX";
            if (rawPublisher.IndexOf("CN=", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var m = Regex.Match(rawPublisher, @"CN=([^,]+)", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    string cn = m.Groups[1].Value.Trim().Trim('"');
                    if (cn.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0)
                        return "Microsoft Corporation (Store)";
                    if (!string.IsNullOrWhiteSpace(cn) && !Regex.IsMatch(cn, @"^[0-9A-Fa-f\-]{16,}$"))
                        return cn + " (Store)";
                }
            }
            return rawPublisher;
        }

        private static int CompareVersionStrings(string v1, string v2)
        {
            try
            {
                Version parsed1, parsed2;
                if (Version.TryParse(v1, out parsed1) && Version.TryParse(v2, out parsed2))
                    return parsed1.CompareTo(parsed2);
            }
            catch { }
            return string.Compare(v1 ?? "", v2 ?? "", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Vérifie de manière fiable si une application (Win32 ou Microsoft Store / AppX) est toujours installée.
        /// </summary>
        public static bool IsAppStillInstalled(InstalledApp app)
        {
            if (app == null) return false;

            if (app.Scope == AppScope.WindowsStore)
            {
                string targetName = !string.IsNullOrWhiteSpace(app.PackageShortName)
                    ? app.PackageShortName
                    : (!string.IsNullOrWhiteSpace(app.PackageFullName) ? app.PackageFullName.Split('_')[0] : "");

                // 1. Vérifier en direct via Get-AppxPackage
                if (!string.IsNullOrWhiteSpace(targetName))
                {
                    try
                    {
                        string safeName = targetName.Replace("'", "''");
                        string cmd = string.Format("if (Get-AppxPackage -Name '{0}' -ErrorAction Stop) {{ exit 10 }} else {{ exit 0 }}", safeName);
                        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(cmd));
                        var psi = new ProcessStartInfo
                        {
                            FileName = "powershell.exe",
                            Arguments = "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + encoded,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true
                        };
                        using (var proc = Process.Start(psi))
                        {
                            if (proc != null && proc.WaitForExit(10000))
                            {
                                if (proc.ExitCode == 10) return true;
                                if (proc.ExitCode == 0) return false;
                            }
                        }
                    }
                    catch { }
                }

                // 2. Fallback Registre + dossier
                if (!string.IsNullOrWhiteSpace(app.InstallLocation) && Directory.Exists(app.InstallLocation))
                    return true;
                return false;
            }

            // Cas Win32 : vérifier la clé de Registre Uninstall exacte
            if (!string.IsNullOrWhiteSpace(app.RegistrySubKeyName))
            {
                try
                {
                    RegistryHive hive = app.IsHiveLocalMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
                    RegistryView view = app.Is64BitView ? RegistryView.Registry64 : RegistryView.Registry32;
                    using (var baseKey = RegistryKey.OpenBaseKey(hive, view))
                    using (var subKey = baseKey.OpenSubKey(UninstallSubKey + @"\" + app.RegistrySubKeyName, false))
                    {
                        if (subKey != null)
                            return true;
                    }
                }
                catch { }
            }

            return false;
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

        private static string GetRegString(RegistryKey key, string valueName)
        {
            object val = key.GetValue(valueName);
            return val != null ? val.ToString() : null;
        }

        private static int GetRegInt(RegistryKey key, string valueName)
        {
            object val = key.GetValue(valueName);
            if (val is int) return (int)val;
            int parsed;
            if (val != null && int.TryParse(val.ToString(), out parsed)) return parsed;
            return 0;
        }

        private static string CleanDirectoryPath(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return null;
            string cleaned = Environment.ExpandEnvironmentVariables(rawPath.Trim()).Trim('"');
            cleaned = cleaned.TrimEnd('\\', '/');
            if (Directory.Exists(cleaned)) return cleaned;
            return null;
        }

        private static string InferInstallLocation(string displayIcon, string uninstallString)
        {
            string[] candidates = { displayIcon, uninstallString };
            foreach (var raw in candidates)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string exePath = ExtractExecutablePath(raw);
                if (string.IsNullOrWhiteSpace(exePath)) continue;

                try
                {
                    string dir = Path.GetDirectoryName(exePath);
                    if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

                    // Ne jamais utiliser System32, Windows, ou InstallShield commun comme dossier d'application !
                    if (IsProtectedSystemDirectory(dir)) continue;

                    return dir;
                }
                catch { }
            }
            return null;
        }

        public static bool IsProtectedSystemDirectory(string dirPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath)) return true;
            try
            {
                string full = Path.GetFullPath(dirPath).TrimEnd('\\', '/');
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\', '/');
                if (full.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) return true;

                string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\', '/');
                string progFiles86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\', '/');
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).TrimEnd('\\', '/');
                if (string.IsNullOrEmpty(localAppData))
                    localAppData = (Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "").TrimEnd('\\', '/');
                string roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData).TrimEnd('\\', '/');
                if (string.IsNullOrEmpty(roamingAppData))
                    roamingAppData = (Environment.GetEnvironmentVariable("APPDATA") ?? "").TrimEnd('\\', '/');
                string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\', '/');
                if (string.IsNullOrEmpty(programData))
                    programData = (Environment.GetEnvironmentVariable("ProgramData") ?? "").TrimEnd('\\', '/');

                string[] protectedExact = {
                    progFiles,
                    progFiles86,
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles).TrimEnd('\\', '/'),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86).TrimEnd('\\', '/'),
                    roamingAppData,
                    localAppData,
                    programData,
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/'),
                    (Environment.GetEnvironmentVariable("USERPROFILE") ?? "").TrimEnd('\\', '/'),
                    Path.Combine(progFiles, "WindowsApps"),
                    Path.Combine(progFiles, "ModifiableWindowsApps"),
                    Path.Combine(localAppData, "Packages"),
                    Path.Combine(localAppData, "Programs"),
                    Path.Combine(localAppData, "Microsoft"),
                    Path.Combine(localAppData, @"Microsoft\WindowsApps"),
                    Path.Combine(roamingAppData, "Microsoft"),
                    Path.Combine(programData, "Microsoft"),
                    Path.Combine(programData, "Packages")
                };

                foreach (var p in protectedExact)
                {
                    if (!string.IsNullOrEmpty(p) && string.Equals(full, p, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                // Protéger les conteneurs AppData partagés quel que soit le compte utilisateur Windows (ex: UAC élevé sous un autre profil)
                string[] protectedSuffixes = {
                    @"\AppData",
                    @"\AppData\Local",
                    @"\AppData\Roaming",
                    @"\AppData\LocalLow",
                    @"\AppData\Local\Programs",
                    @"\AppData\Local\Packages",
                    @"\AppData\Local\Microsoft",
                    @"\AppData\Local\Microsoft\WindowsApps",
                    @"\AppData\Roaming\Microsoft"
                };
                foreach (var suffix in protectedSuffixes)
                {
                    if (full.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                // Protéger tout dossier système WindowsApps racine sur n'importe quel lecteur
                string folderName = Path.GetFileName(full);
                if (string.Equals(folderName, "WindowsApps", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(folderName, "ModifiableWindowsApps", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(folderName, "Packages", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(folderName, "SystemApps", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (full.IndexOf(@"InstallShield Installation Information", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    full.IndexOf(@"Package Cache", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                // Racine de lecteur (ex: C:\)
                if (full.Length <= 3) return true;
            }
            catch
            {
                return true;
            }
            return false;
        }

        public static string ExtractExecutablePath(string commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine)) return null;
            string s = commandLine.Trim();

            // Si commence par un guillemet
            if (s.StartsWith("\""))
            {
                int endQuote = s.IndexOf('"', 1);
                if (endQuote > 1)
                {
                    string candidate = s.Substring(1, endQuote - 1);
                    if (File.Exists(candidate)) return candidate;
                }
            }

            // Sinon, chercher .exe ou .ico suivi d'espace/virgule/fin
            var match = Regex.Match(s, @"^([a-zA-Z]:\\[^:*?""<>|]+?\.(?:exe|ico|dll|msi))", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                string candidate = match.Groups[1].Value;
                if (File.Exists(candidate)) return candidate;
            }

            return null;
        }

        private static DateTime? ParseInstallDate(string rawDate, string installLocation)
        {
            if (!string.IsNullOrWhiteSpace(rawDate))
            {
                DateTime dt;
                if (DateTime.TryParseExact(rawDate.Trim(), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                {
                    if (dt.Year >= 1995 && dt.Year <= 2100) return dt;
                }
                if (DateTime.TryParse(rawDate.Trim(), out dt))
                {
                    if (dt.Year >= 1995 && dt.Year <= 2100) return dt;
                }
            }

            if (!string.IsNullOrWhiteSpace(installLocation) && Directory.Exists(installLocation))
            {
                try
                {
                    return Directory.GetCreationTime(installLocation);
                }
                catch { }
            }
            return null;
        }

        public static long FastCalculateDirectorySize(string dirPath, int maxDepth = 2)
        {
            if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath)) return 0;
            long total = 0;
            try
            {
                var dirInfo = new DirectoryInfo(dirPath);
                foreach (var fi in dirInfo.GetFiles())
                {
                    try { total += fi.Length; } catch { }
                }

                if (maxDepth > 0)
                {
                    foreach (var subDir in dirInfo.GetDirectories())
                    {
                        try
                        {
                            if ((subDir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            total += FastCalculateDirectorySize(subDir.FullName, maxDepth - 1);
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return total;
        }
    }
}
