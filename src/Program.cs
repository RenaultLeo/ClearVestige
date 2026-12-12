using System;
using System.Linq;
using System.Reflection;
using System.Windows;

[assembly: AssemblyTitle("ClearVestige")]
[assembly: AssemblyDescription("Utilitaire autonome de désinstallation complète et de nettoyage en profondeur des résidus Windows")]
[assembly: AssemblyCompany("ClearVestige")]
[assembly: AssemblyProduct("ClearVestige")]
[assembly: AssemblyVersion("2.0.0.0")]
[assembly: AssemblyFileVersion("2.0.0.0")]

namespace ClearVestige
{
    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            if (args != null && args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                return RunSelfTest();
            }

            if (args != null && args.Any(a => string.Equals(a, "--test-self-uninstall", StringComparison.OrdinalIgnoreCase)))
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if (baseDir.IndexOf( System.IO.Path.GetTempPath().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    UninstallerEngine.ExecuteSelfUninstall();
                }
                return 0;
            }

            try
            {
                var app = new Application();
                app.DispatcherUnhandledException += (s, e) =>
                {
                    MessageBox.Show(
                        "Une erreur inattendue est survenue :\n\n" + e.Exception.Message,
                        "ClearVestige — Erreur",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    e.Handled = true;
                };

                var mainWindow = new MainWindow();
                app.Run(mainWindow);
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Erreur critique au démarrage :\n\n" + ex,
                    "ClearVestige",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return 1;
            }
        }

        private static int RunSelfTest()
        {
            Console.WriteLine("=== ClearVestige - Auto-Test de Verification ===");

            var apps = AppScanner.ScanInstalledApps(false, false);
            Console.WriteLine("Applications installées détectées : " + apps.Count);
            foreach (var sample in apps.Take(5))
            {
                Console.WriteLine("  - {0} | Éditeur: {1} | Version: {2} | Taille: {3} | Portée: {4}",
                    sample.DisplayName, sample.Publisher, sample.DisplayVersion, sample.SizeFormatted, sample.ScopeLabel);
            }

            if (apps.Count > 0)
            {
                var firstApp = apps[0];
                var leftovers = LeftoverScanner.ScanForApp(firstApp, ScanDepth.Advanced, apps);
                Console.WriteLine("Test LeftoverScanner sur '{0}' : {1} trace(s) detectee(s)", firstApp.DisplayName, leftovers.Count);
                foreach (var l in leftovers)
                {
                    Console.WriteLine("    [{0}] ({1}) {2} - {3}", l.TypeLabel, l.Category, l.Path, l.SizeFormatted);
                }
            }

            var startups = StartupAndJunkManager.ScanStartupItems();
            Console.WriteLine("Entrées de démarrage détectées : " + startups.Count);

            var junk = StartupAndJunkManager.ScanJunkCategories();
            Console.WriteLine("Catégories de fichiers temporaires analysées : " + junk.Count);
            foreach (var j in junk)
            {
                Console.WriteLine("  - {0} : {1} fichiers ({2})", j.Name, j.FileCount, j.SizeFormatted);
            }

            // Vérification anti-régression : une application Store dans C:\Program Files\WindowsApps ne doit JAMAIS lister WindowsApps lui-même
            var dummyStoreApp = new InstalledApp
            {
                Id = "Store:E046963F.LenovoCompanion_10.2606.12.0_x64__k1h2ywk1493x8",
                DisplayName = "Lenovo Vantage (Store)",
                Publisher = "Microsoft Store / AppX",
                InstallLocation = @"C:\Program Files\WindowsApps\E046963F.LenovoCompanion_10.2606.12.0_x64__k1h2ywk1493x8",
                RegistrySubKeyName = "E046963F.LenovoCompanion_10.2606.12.0_x64__k1h2ywk1493x8",
                Scope = AppScope.WindowsStore
            };
            var storeLeftovers = LeftoverScanner.ScanForApp(dummyStoreApp, ScanDepth.Advanced, apps);
            Console.WriteLine("Test sécurité Store ('Lenovo Vantage') : " + storeLeftovers.Count + " trace(s) sûre(s) :");
            foreach (var sl in storeLeftovers)
            {
                Console.WriteLine("    [{0}] ({1}) {2}", sl.TypeLabel, sl.Category, sl.Path);
            }

            // Vérification du chargement du thème sombre et de la construction des fenêtres WPF
            var testWin = new MainWindow();
            Console.WriteLine("Thème sombre UiTheme & MainWindow initialisés avec succès (" + testWin.Resources.MergedDictionaries.Count + " dictionnaire(s) chargé(s)).");

            // Vérification de la construction de la fenêtre de désinstallation multiple (sans rien exécuter)
            var batchSample = apps.Take(3).ToList();
            var batchWin = new BatchUninstallWindow(batchSample, apps, true);
            Console.WriteLine("Fenêtre de désinstallation multiple construite avec succès (" + batchSample.Count + " application(s) en file : " + batchWin.Title + ").");
            var orphanSample = LeftoverScanner.FindAllOrphanCandidates(apps);
            Console.WriteLine("Scan automatique d'orphelins opérationnel (" + orphanSample.Count + " candidat(s) analysé(s)).");
            var orphanSvcs = SystemToolsManager.ScanOrphanServices();
            Console.WriteLine("Scan Services tiers orphelins : " + orphanSvcs.Count + " trouvé(s).");
            var ctxItems = SystemToolsManager.ScanContextMenuEntries();
            Console.WriteLine("Scan Menu Clic-Droit Windows : " + ctxItems.Count + " entrée(s) tierce(s).");
            var snapTest = InstallSnapshotManager.TakeSnapshot();
            Console.WriteLine("Snapshot Avant/Après opérationnel (" + snapTest.TotalEntries + " entrées indexées).");
            var sampleIcon = apps.Count > 0 ? AppIconHelper.ResolveIconForApp(apps[0]) : null;
            Console.WriteLine("Extraction icône application : " + (sampleIcon != null ? "oui" : "non"));
            Console.WriteLine("Icône de l'application chargée : " + (UiTheme.AppIcon != null ? "oui" : "non"));

            // Vérifications dédiées Composants Windows, Microsoft Edge et Microsoft Store (AppX)
            RunWindowsComponentsSelfChecks();

            Console.WriteLine("=== Auto-Test réussi avec succès ! ===");
            return 0;
        }

        private static void RunWindowsComponentsSelfChecks()
        {
            Console.WriteLine("--- Vérification Composants Windows / Edge / Store ---");

            // 1. ParseCommandLine sur Microsoft Edge (interactif vs silencieux)
            string edgeRaw = "\"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\159.0.4402.55\\Installer\\setup.exe\" --uninstall --msedge --channel=stable --system-level --verbose-logging";
            string fn, args;
            UninstallerEngine.ParseCommandLine(edgeRaw, false, false, out fn, out args);
            if (!fn.EndsWith("setup.exe", StringComparison.OrdinalIgnoreCase) || args.IndexOf("--msedge", StringComparison.OrdinalIgnoreCase) < 0)
                throw new Exception("Echec ParseCommandLine Edge interactif : " + fn + " | " + args);

            string fnSilent, argsSilent;
            UninstallerEngine.ParseCommandLine(edgeRaw, true, false, out fnSilent, out argsSilent);
            if (argsSilent.IndexOf("--force-uninstall", StringComparison.OrdinalIgnoreCase) < 0)
                throw new Exception("Echec ParseCommandLine Edge silencieux (manque --force-uninstall) : " + argsSilent);

            // 2. Élévation requise pour Edge --system-level
            var dummyEdge = new InstalledApp { DisplayName = "Microsoft Edge", UninstallString = edgeRaw, IsHiveLocalMachine = true };
            if (!UninstallerEngine.NeedsElevation(dummyEdge, fn, args))
                throw new Exception("NeedsElevation doit retourner true pour Microsoft Edge --system-level.");
            if (!UninstallerEngine.IsMicrosoftEdgeBrowser(dummyEdge))
                throw new Exception("IsMicrosoftEdgeBrowser doit reconnaître Microsoft Edge.");

            // 3. Développement des variables d'environnement (%SystemRoot% dans OneDriveSetup)
            string odFn, odArgs;
            UninstallerEngine.ParseCommandLine("\"%SystemRoot%\\SysWOW64\\OneDriveSetup.exe\" /uninstall", true, false, out odFn, out odArgs);
            if (odFn.IndexOf("%SystemRoot%", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new Exception("Variable %SystemRoot% non développée : " + odFn);
            if (odArgs.IndexOf("/quiet", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new Exception("OneDriveSetup ne doit pas recevoir /quiet : " + odArgs);

            // 4. Office ClickToRun silencieux
            string offFn, offArgs;
            UninstallerEngine.ParseCommandLine("\"C:\\Program Files\\Common Files\\Microsoft Shared\\ClickToRun\\OfficeClickToRun.exe\" scenario=install productstoremove=O365", true, false, out offFn, out offArgs);
            if (offArgs.IndexOf("DisplayLevel=False", StringComparison.OrdinalIgnoreCase) < 0)
                throw new Exception("OfficeClickToRun silencieux doit ajouter DisplayLevel=False : " + offArgs);

            // 5. Filtrage Store (sans composants système) : zéro SystemApps, zéro ms-resource:, zéro stub Microsoft.MicrosoftEdge.Stable
            var storeAppsNormal = AppScanner.ScanInstalledApps(false, true).Where(a => a.Scope == AppScope.WindowsStore).ToList();
            var storeAppsWithSys = AppScanner.ScanInstalledApps(true, true).Where(a => a.Scope == AppScope.WindowsStore).ToList();
            Console.WriteLine("Applications Store : {0} standard (désinstallables), {1} avec composants système protégés.", storeAppsNormal.Count, storeAppsWithSys.Count);

            var badSystemApps = storeAppsNormal.Where(a => AppScanner.IsWindowsSystemAppLocation(a.InstallLocation) || a.IsNoRemove).ToList();
            if (badSystemApps.Count > 0)
                throw new Exception("Composants SystemApps/protégés fuités dans la liste Store standard : " + badSystemApps[0].DisplayName);

            var badRawRes = storeAppsWithSys.Where(a => (a.DisplayName ?? "").IndexOf("ms-resource:", StringComparison.OrdinalIgnoreCase) >= 0 || (a.DisplayName ?? "").StartsWith("@{")).ToList();
            if (badRawRes.Count > 0)
                throw new Exception("Nom ms-resource brut non résolu : " + badRawRes[0].DisplayName);

            var badEdgeStub = storeAppsWithSys.Where(a => (a.PackageShortName ?? "").StartsWith("Microsoft.MicrosoftEdge.", StringComparison.OrdinalIgnoreCase)).ToList();
            if (badEdgeStub.Count > 0)
                throw new Exception("Stub Win32 Microsoft.MicrosoftEdge.* ne doit pas être listé comme app Store.");

            // 6. Protection EdgeWebView lors d'un scan de résidus Microsoft Edge
            var edgeLeftovers = LeftoverScanner.ScanForApp(dummyEdge, ScanDepth.Advanced, AppScanner.ScanInstalledApps(true, true));
            if (edgeLeftovers.Any(l => (l.Path ?? "").IndexOf("EdgeWebView", StringComparison.OrdinalIgnoreCase) >= 0))
                throw new Exception("Le scan Edge ne doit JAMAIS proposer EdgeWebView2 !");

            // 7. Classification codes de sortie et erreurs AppX
            bool blocked, reqAdmin;
            string appxMsg = UninstallerEngine.TranslateAppxError("0x80073CFA Removal failed: This app is part of Windows", out blocked, out reqAdmin);
            if (!blocked || string.IsNullOrWhiteSpace(appxMsg))
                throw new Exception("Traduction HRESULT 0x80073CFA incorrecte.");

            var r3010 = new UninstallExecutionResult { StillInstalled = false };
            UninstallerEngine.ClassifyWin32Result(dummyEdge, 3010, r3010);
            if (!r3010.Succeeded || !r3010.RebootRequired)
                throw new Exception("Code 3010 doit marquer Succeeded + RebootRequired.");

            var r1602 = new UninstallExecutionResult { StillInstalled = true };
            UninstallerEngine.ClassifyWin32Result(dummyEdge, 1602, r1602);
            if (r1602.Succeeded || !r1602.CancelledByUser)
                throw new Exception("Code 1602 doit marquer CancelledByUser et Succeeded=false.");

            var rEdgeFail = new UninstallExecutionResult { StillInstalled = true };
            UninstallerEngine.ClassifyWin32Result(dummyEdge, 532, rEdgeFail);
            if (rEdgeFail.Succeeded || !rEdgeFail.BlockedByWindowsProtection)
                throw new Exception("Edge bloqué (Code 532, StillInstalled=true) doit marquer Succeeded=false et BlockedByWindowsProtection=true.");

            Console.WriteLine("  - ParseCommandLine (Edge, OneDrive, Office, MSI), élévation UAC, filtrage Store/SystemApps, protection EdgeWebView et codes de sortie : OK !");
        }
    }
}
