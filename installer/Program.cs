using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Vestigo.Installer.Actions.Logic;

using WixSharp;
using WixSharp.CommonTasks;

namespace Vestigo.Installer;

static class Program
{
    const string DefaultServerRelative = "publish-x64/server";
    const string WindowsServiceName = "Vestigo";
    const string Manufacturer = "Nefarius Software Solutions";

    internal const string EnvServer = "VESTIGO_INSTALLER_SERVER";
    internal const string EnvOut = "VESTIGO_INSTALLER_OUT";
    internal const string EnvUpdater = "VESTIGO_INSTALLER_UPDATER";
    internal const string EnvNefcon = "VESTIGO_INSTALLER_NEFCON";
    internal const string EnvDebugView = "VESTIGO_INSTALLER_DEBUGVIEW";
    internal const string EnvRipgrep = "VESTIGO_INSTALLER_RIPGREP";
    internal const string EnvCredentialProvider = "VESTIGO_INSTALLER_CREDPROVIDER";
    internal const string EnvInputHelper = "VESTIGO_INSTALLER_INPUTHELPER";
    const string InputHelperExecutableName = "Vestigo.InputHelper.exe";
    const string CredentialProviderFileName = "Vestigo.CredentialProvider.dll";
    const string NefconExecutableName = "nefconc.exe";
    const string NefconLicenseName = "nefcon-LICENSE.txt";
    const string DebugViewExecutableName = "DebugViewConsole.exe";
    const string DebugViewLicenseName = "DebugViewPP-LICENSE.txt";
    const string RipgrepExecutableName = "rg.exe";
    const string RipgrepLicenseName = "ripgrep-LICENSE.txt";
    internal const string UpdaterFeature = "Updater";
    const string UpdaterExecutableName = "Nefarius_Vestigo_Updater.exe";
    const string UpdaterConfigurationName = "Nefarius_Vestigo_Updater.json";
    const string NoticesName = "THIRD-PARTY-NOTICES.txt";
    const string ActionsPackageName = "Vestigo.Installer.Actions.CA.dll";
    const string AssetsDirectoryName = "Assets";
    const string BannerImageName = "banner.bmp";
    const string DialogImageName = "dialog.bmp";
    const string ProductIconName = "vestigo.ico";

    static int Main(string[] args)
    {
        try
        {
            Options options = Options.Parse(args);
            options.Validate();

            string licensePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "License.rtf"));
            string updaterConfigurationPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, UpdaterConfigurationName));
            string noticesPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, NoticesName));
            string bannerPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, AssetsDirectoryName, BannerImageName));
            string dialogPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, AssetsDirectoryName, DialogImageName));
            string productIconPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, AssetsDirectoryName, ProductIconName));
            if (!System.IO.File.Exists(licensePath))
            {
                throw new FileNotFoundException($"License file not found: {licensePath}");
            }

            if (!System.IO.File.Exists(bannerPath))
            {
                throw new FileNotFoundException($"Installer banner bitmap not found: {bannerPath}");
            }

            if (!System.IO.File.Exists(dialogPath))
            {
                throw new FileNotFoundException($"Installer dialog bitmap not found: {dialogPath}");
            }

            if (!System.IO.File.Exists(productIconPath))
            {
                throw new FileNotFoundException($"Installer product icon not found: {productIconPath}");
            }

            if (!System.IO.File.Exists(updaterConfigurationPath))
            {
                throw new FileNotFoundException($"Updater configuration not found: {updaterConfigurationPath}");
            }

            string nefconLicensePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, NefconLicenseName));
            if (!System.IO.File.Exists(noticesPath))
            {
                throw new FileNotFoundException($"Third-party notices not found: {noticesPath}");
            }

            if (!System.IO.File.Exists(nefconLicensePath))
            {
                throw new FileNotFoundException($"nefcon license not found: {nefconLicensePath}");
            }

            string debugViewLicensePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, DebugViewLicenseName));
            if (!System.IO.File.Exists(debugViewLicensePath))
            {
                throw new FileNotFoundException($"DebugView++ license not found: {debugViewLicensePath}");
            }

            string ripgrepLicensePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, RipgrepLicenseName));
            if (!System.IO.File.Exists(ripgrepLicensePath))
            {
                throw new FileNotFoundException($"ripgrep license not found: {ripgrepLicensePath}");
            }

            if (!string.Equals(Path.GetFileName(options.NefconExe), NefconExecutableName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"The nefcon executable must be named {NefconExecutableName}.");
            }

            if (!string.Equals(Path.GetFileName(options.DebugViewExe), DebugViewExecutableName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"The DebugViewConsole executable must be named {DebugViewExecutableName}.");
            }

            if (!string.Equals(Path.GetFileName(options.RipgrepExe), RipgrepExecutableName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"The ripgrep executable must be named {RipgrepExecutableName}.");
            }

            if (!string.Equals(Path.GetFileName(options.CredentialProviderDll), CredentialProviderFileName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"The Credential Provider DLL must be named {CredentialProviderFileName}.");
            }

            if (!string.Equals(Path.GetFileName(options.InputHelperExe), InputHelperExecutableName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"The input helper executable must be named {InputHelperExecutableName}.");
            }

            if (!string.Equals(Path.GetFileName(options.UpdaterExe), UpdaterExecutableName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"The updater executable must be named {UpdaterExecutableName} so its configuration is discovered.");
            }

            UpdaterRegistry registry = UpdaterRegistry.Read(updaterConfigurationPath);
            Version version = ReadProductVersion(options.ServerPublishDir);

            Feature feature = new(ModuleSelection.ServerFeature, "Vestigo MCP server for driver and application development.");
            Feature updaterFeature = new(
                UpdaterFeature,
                "Installs the Vestigo updater and registers it for the installing user.")
            {
                Id = UpdaterFeature
            };
            feature.Add(updaterFeature);

            // One child feature per module; nesting follows the module dependencies. Each owns only a registry marker
            // so Windows Installer tracks its state; the binaries all live in the Server feature.
            // External plugins are independently deployed in protected ProgramData storage, never MSI features.
            Dictionary<string, Feature> moduleFeatures = new(StringComparer.OrdinalIgnoreCase);
            List<RegKey> moduleRegistry = [];
            foreach (ModuleDefinition module in ModuleSelection.All)
            {
                Feature moduleFeature = new(module.Name, module.Description) { Id = module.Name };
                moduleFeatures[module.Name] = moduleFeature;
                (module.Parent is null ? feature : moduleFeatures[module.Parent]).Add(moduleFeature);
                moduleRegistry.Add(new RegKey(
                    moduleFeature,
                    RegistryHive.LocalMachine,
                    @"SOFTWARE\Nefarius Software Solutions\Vestigo\Modules",
                    new RegValue(module.Name, "1") { Win64 = true })
                {
                    Win64 = true
                });
            }

            WixSharp.File inputHelper = new(feature, options.InputHelperExe);
            Files files = new(feature, Path.Combine(options.ServerPublishDir, "*.*"), IncludeInPublishedFile)
            {
                OnProcess = file =>
                {
                    if (!string.Equals(Path.GetFileName(file.Name), "Vestigo.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    file.ServiceInstaller = new ServiceInstaller(WindowsServiceName)
                    {
                        DisplayName = "Vestigo MCP Server",
                        Description = "Windows MCP server for driver and application development.",
                        Start = SvcStartType.auto,
                        // Recovery: restart after the first two crashes, then leave the service stopped
                        // so a crash loop is visible; the failure counter resets after a day.
                        FirstFailureActionType = FailureActionType.restart,
                        SecondFailureActionType = FailureActionType.restart,
                        ThirdFailureActionType = FailureActionType.none,
                        RestartServiceDelayInSeconds = 5,
                        ResetPeriodInDays = 1,
                        StartOn = SvcEvent.Install,
                        StopOn = SvcEvent.InstallUninstall_Wait,
                        RemoveOn = SvcEvent.Uninstall_Wait
                    };
                }
            };

            WixObject[] items =
            [
                new Dir(
                    @"%ProgramFiles64Folder%\Nefarius Software Solutions\Vestigo",
                    files,
                    inputHelper,
                    new WixSharp.File(updaterFeature, options.UpdaterExe),
                    new WixSharp.File(updaterFeature, updaterConfigurationPath),
                    new WixSharp.File(feature, noticesPath),
                    new Dir(
                        "tools",
                        new WixSharp.File(feature, options.NefconExe),
                        new WixSharp.File(feature, nefconLicensePath),
                        new WixSharp.File(feature, options.DebugViewExe),
                        new WixSharp.File(feature, debugViewLicensePath),
                        new WixSharp.File(feature, options.RipgrepExe),
                        new WixSharp.File(feature, ripgrepLicensePath)),
                    // Stage the Credential Provider DLL with the Server feature (inert until registered by
                    // VestigoDeployCredentialProvider when &SystemInteractiveLogon=3) so every module feature
                    // stays registry-only and Modify never requires the original MSI CAB.
                    new Dir(
                        feature,
                        "credential-provider",
                        new WixSharp.File(feature, options.CredentialProviderDll))),
                new RegKey(
                    updaterFeature,
                    RegistryHive.LocalMachine,
                    registry.Key,
                    new RegValue(registry.Value, version.ToString()) { Win64 = true })
                {
                    Win64 = true
                },
                // Windows Installer keeps ARPPRODUCTICON under Installer\Products only; Settings > Apps and
                // third-party inventories read DisplayIcon, so point it at the installed executable's icon.
                new RegKey(
                    feature,
                    RegistryHive.LocalMachine,
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\[ProductCode]",
                    new RegValue("DisplayIcon", "[INSTALLDIR]Vestigo.exe,0") { Win64 = true })
                {
                    Win64 = true
                },
                .. moduleRegistry
            ];

            Project project = new("Vestigo MCP Server", items)
            {
                GUID = new Guid("7c2e1a44-6b8f-4d3a-9e15-2f6a8c0d4b71"),
                UpgradeCode = new Guid("9a4d6e28-1c7b-4f05-8d3e-5b2c7a9f0e64"),
                Platform = Platform.x64,
                Scope = InstallScope.perMachine,
                UI = WUI.WixUI_FeatureTree,
                LicenceFile = licensePath,
                BannerImage = bannerPath,
                BackgroundImage = dialogPath,
                Version = version,
                OutDir = options.OutputDir,
                OutFileName = "Vestigo-v" + version
            };
            project.ControlPanelInfo.Manufacturer = Manufacturer;
            project.ControlPanelInfo.ProductIcon = productIconPath;
            project.MajorUpgrade = MajorUpgrade.Default;
            WixExtension.UI.PreferredVersion = "5.0.2";
            AspNetRuntimeCheck.Apply(project);
            // Registration is per installing user and must not fail the service install.
            // &Updater=3 is the local install action. NOT (REMOVE~="ALL") still allows
            // registration when REMOVE lists unrelated features.
            // !Updater=3 AND &Updater=2 is this product's installed-to-absent transition
            // (Modify or uninstall). MajorUpgrade.Default removes the old product after
            // InstallInitialize, so a legacy scheduled task is cleared before
            // RemoveExistingProducts when the upgrade leaves Updater absent.
            project.AddAction(UpdaterAction(
                "RegisterVestigoUpdater",
                "--install --silent --override-success-code 0",
                When.After,
                Step.InstallFinalize,
                new Condition("NOT (REMOVE~=\"ALL\") AND &Updater=3 AND UserSID<>\"S-1-5-18\"")));
            project.AddAction(UpdaterAction(
                "DeregisterVestigoUpdater",
                "--uninstall --silent --override-success-code 0",
                When.Before,
                Step.RemoveFiles,
                new Condition("!Updater=3 AND &Updater=2")));
            project.AddAction(UpdaterAction(
                "DeregisterLegacyVestigoUpdater",
                "--uninstall --silent --override-success-code 0",
                When.Before,
                Step.RemoveExistingProducts,
                new Condition("WIX_UPGRADE_DETECTED AND &Updater=2")));

            string actionsPackagePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ActionsPackageName));
            if (!System.IO.File.Exists(actionsPackagePath))
            {
                throw new FileNotFoundException($"Custom action package not found: {actionsPackagePath}");
            }

            project.WixSourceGenerated += document => ListenPage.Generate(document, actionsPackagePath, UpdaterFeature);

            string msi = project.BuildMsi();
            if (!System.IO.File.Exists(msi))
            {
                throw new InvalidOperationException($"WiX did not produce '{msi}'.");
            }

            System.IO.File.WriteAllText(
                Path.Combine(options.OutputDir, "current-msi.txt"),
                Path.GetFileName(msi) + Environment.NewLine);
            Console.WriteLine(msi);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    static InstalledFileAction UpdaterAction(
        string id,
        string arguments,
        When when,
        Step step,
        Condition condition)
    {
        InstalledFileAction action = new(
            new Id(id),
            UpdaterExecutableName,
            arguments,
            Return.ignore,
            when,
            step,
            condition)
        {
            Execute = Execute.immediate,
            Impersonate = true
        };
        action.Name = id;
        return action;
    }

    static bool IncludeInPublishedFile(string path)
    {
        string leaf = Path.GetFileName(path);
        return !leaf.Equals("appsettings.Development.json", StringComparison.OrdinalIgnoreCase) &&
               !leaf.Equals("appsettings.Production.json", StringComparison.OrdinalIgnoreCase);
    }

    static Version ReadProductVersion(string serverPublishDir)
    {
        string exePath = Path.Combine(serverPublishDir, "Vestigo.exe");
        if (!System.IO.File.Exists(exePath))
        {
            return new Version(1, 0, 0);
        }

        FileVersionInfo info = FileVersionInfo.GetVersionInfo(exePath);
        return TryParseVersion(info.ProductVersion ?? info.FileVersion, out Version? version)
            ? version
            : new Version(1, 0, 0);
    }

    static bool TryParseVersion(string? raw, [NotNullWhen(true)] out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string numeric = raw.Split('+', 2)[0].Split('-', 2)[0].Trim();
        string[] parts = numeric.Split('.');
        try
        {
            int major = parts.Length > 0 ? int.Parse(parts[0], CultureInfo.InvariantCulture) : 0;
            int minor = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0;
            int build = parts.Length > 2 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : 0;
            int revision = parts.Length > 3 ? int.Parse(parts[3], CultureInfo.InvariantCulture) : 0;
            version = new Version(major, minor, build, revision);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    sealed class Options
    {
        public required string ServerPublishDir { get; init; }

        public required string OutputDir { get; init; }

        public required string UpdaterExe { get; init; }

        public required string NefconExe { get; init; }

        public required string DebugViewExe { get; init; }

        public required string RipgrepExe { get; init; }

        public required string CredentialProviderDll { get; init; }

        public required string InputHelperExe { get; init; }

        public static Options Parse(string[] args)
        {
            string cwd = Directory.GetCurrentDirectory();
            string server = Path.GetFullPath(Path.Combine(cwd, DefaultServerRelative));
            string output = Path.GetFullPath(Path.Combine(cwd, "publish-x64", "installer"));
            string updater = "";
            string nefcon = "";
            string debugView = "";
            string ripgrep = "";
            string credprovider = "";
            string inputHelper = "";
            ApplyEnvironmentOverrides(ref server, ref output, ref updater, ref nefcon, ref debugView, ref ripgrep, ref credprovider, ref inputHelper);

            for (int i = 0; i < args.Length; i++)
            {
                string argument = args[i];
                if (argument is "--server" or "-s")
                {
                    server = RequirePath(args, ref i, "server");
                }
                else if (argument is "--out" or "-o")
                {
                    output = RequirePath(args, ref i, "out");
                }
                else if (argument is "--updater" or "-u")
                {
                    updater = RequirePath(args, ref i, "updater");
                }
                else if (argument is "--nefcon" or "-n")
                {
                    nefcon = RequirePath(args, ref i, "nefcon");
                }
                else if (argument is "--debugview")
                {
                    debugView = RequirePath(args, ref i, "debugview");
                }
                else if (argument is "--ripgrep")
                {
                    ripgrep = RequirePath(args, ref i, "ripgrep");
                }
                else if (argument is "--credprovider")
                {
                    credprovider = RequirePath(args, ref i, "credprovider");
                }
                else if (argument is "--inputhelper")
                {
                    inputHelper = RequirePath(args, ref i, "inputhelper");
                }
                else if (argument is "--help" or "-h")
                {
                    Console.WriteLine("""
                        Vestigo MCP Server — MSI builder (WixSharp / WiX 5.0.2)

                          --server,    -s <dir>   Published server output (default: ./publish-x64/server)
                          --out,       -o <dir>   MSI output directory (default: ./publish-x64/installer)
                          --updater,   -u <file>  Staged Nefarius_Vestigo_Updater.exe
                          --nefcon,    -n <file>  Staged nefconc.exe (installed under tools\)
                          --debugview     <file>  Staged DebugViewConsole.exe (installed under tools\)
                          --ripgrep       <file>  Staged rg.exe (installed under tools\)
                          --credprovider  <file>  Staged Vestigo.CredentialProvider.dll (installed under credential-provider\)
                          --inputhelper   <file>  Staged Vestigo.InputHelper.exe (installed next to Vestigo.exe)

                        Environment: VESTIGO_INSTALLER_SERVER, VESTIGO_INSTALLER_OUT, VESTIGO_INSTALLER_UPDATER, VESTIGO_INSTALLER_NEFCON, VESTIGO_INSTALLER_DEBUGVIEW, VESTIGO_INSTALLER_RIPGREP, VESTIGO_INSTALLER_CREDPROVIDER, VESTIGO_INSTALLER_INPUTHELPER
                        """);
                    Environment.Exit(0);
                }
                else
                {
                    throw new ArgumentException($"Unknown argument: {argument}");
                }
            }

            return new Options
            {
                ServerPublishDir = server,
                OutputDir = output,
                UpdaterExe = updater,
                NefconExe = nefcon,
                DebugViewExe = debugView,
                RipgrepExe = ripgrep,
                CredentialProviderDll = credprovider,
                InputHelperExe = inputHelper
            };
        }

        public void Validate()
        {
            if (!Directory.Exists(ServerPublishDir))
            {
                throw new DirectoryNotFoundException($"Server publish directory not found: {ServerPublishDir}");
            }

            if (!System.IO.File.Exists(Path.Combine(ServerPublishDir, "Vestigo.exe")))
            {
                throw new FileNotFoundException($"Expected Vestigo.exe under {ServerPublishDir}");
            }

            // The update feed models need this assembly at runtime (System.Text.Json loads it for
            // [JsonSchemaType]); the installer job consumes a prebuilt payload, so check it here too.
            if (!System.IO.File.Exists(Path.Combine(ServerPublishDir, "NJsonSchema.Annotations.dll")))
            {
                throw new FileNotFoundException($"Expected NJsonSchema.Annotations.dll under {ServerPublishDir}");
            }

            if (!System.IO.File.Exists(UpdaterExe))
            {
                throw new FileNotFoundException($"Updater executable not found: {UpdaterExe}");
            }

            if (!System.IO.File.Exists(NefconExe))
            {
                throw new FileNotFoundException($"nefcon executable not found: {NefconExe}");
            }

            if (!System.IO.File.Exists(DebugViewExe))
            {
                throw new FileNotFoundException($"DebugViewConsole executable not found: {DebugViewExe}");
            }

            if (!System.IO.File.Exists(RipgrepExe))
            {
                throw new FileNotFoundException($"ripgrep executable not found: {RipgrepExe}");
            }

            if (!string.Equals(Path.GetFileName(CredentialProviderDll), CredentialProviderFileName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"The Credential Provider DLL must be named {CredentialProviderFileName}.");
            }

            if (!System.IO.File.Exists(CredentialProviderDll))
            {
                throw new FileNotFoundException($"Credential Provider DLL not found: {CredentialProviderDll}");
            }

            if (!string.Equals(Path.GetFileName(InputHelperExe), InputHelperExecutableName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"The input helper executable must be named {InputHelperExecutableName}.");
            }

            if (!System.IO.File.Exists(InputHelperExe))
            {
                throw new FileNotFoundException($"Input helper executable not found: {InputHelperExe}");
            }

            Directory.CreateDirectory(OutputDir);
        }

        static void ApplyEnvironmentOverrides(
            ref string server,
            ref string output,
            ref string updater,
            ref string nefcon,
            ref string debugView,
            ref string ripgrep,
            ref string credprovider,
            ref string inputHelper)
        {
            string? ripgrepOverride = Environment.GetEnvironmentVariable(EnvRipgrep);
            if (!string.IsNullOrWhiteSpace(ripgrepOverride))
            {
                ripgrep = Path.GetFullPath(ripgrepOverride);
            }

            string? nefconOverride = Environment.GetEnvironmentVariable(EnvNefcon);
            if (!string.IsNullOrWhiteSpace(nefconOverride))
            {
                nefcon = Path.GetFullPath(nefconOverride);
            }

            string? debugViewOverride = Environment.GetEnvironmentVariable(EnvDebugView);
            if (!string.IsNullOrWhiteSpace(debugViewOverride))
            {
                debugView = Path.GetFullPath(debugViewOverride);
            }

            string? serverOverride = Environment.GetEnvironmentVariable(EnvServer);
            if (!string.IsNullOrWhiteSpace(serverOverride))
            {
                server = Path.GetFullPath(serverOverride);
            }

            string? outputOverride = Environment.GetEnvironmentVariable(EnvOut);
            if (!string.IsNullOrWhiteSpace(outputOverride))
            {
                output = Path.GetFullPath(outputOverride);
            }

            string? updaterOverride = Environment.GetEnvironmentVariable(EnvUpdater);
            if (!string.IsNullOrWhiteSpace(updaterOverride))
            {
                updater = Path.GetFullPath(updaterOverride);
            }

            string? credproviderOverride = Environment.GetEnvironmentVariable(EnvCredentialProvider);
            if (!string.IsNullOrWhiteSpace(credproviderOverride))
            {
                credprovider = Path.GetFullPath(credproviderOverride);
            }

            string? inputHelperOverride = Environment.GetEnvironmentVariable(EnvInputHelper);
            if (!string.IsNullOrWhiteSpace(inputHelperOverride))
            {
                inputHelper = Path.GetFullPath(inputHelperOverride);
            }
        }

        static string RequirePath(string[] args, ref int index, string name)
        {
            if (index + 1 >= args.Length)
            {
                throw new ArgumentException($"Missing value for --{name}.");
            }

            index++;
            return Path.GetFullPath(args[index]);
        }
    }
}
