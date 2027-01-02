#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows.Forms;

using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

using Vestigo.Installer.Actions.Logic;

using WixToolset.Dtf.WindowsInstaller;

namespace Vestigo.Installer.Actions
{
    /// <summary>
    ///     MSI custom actions for the access and authentication pages. Token values are never written to the MSI log.
    ///     Properties: VESTIGO_LISTEN_MODE, VESTIGO_AUTH_MODE, VESTIGO_PORT, VESTIGO_API_TOKEN (public, hidden token),
    ///     VESTIGO_ROOTS_MODE, VESTIGO_ROOTS_ACCESS,
    ///     VESTIGO_INPUT_ERROR (dialog validation text),
    ///     VESTIGO_TOKEN_SUGGESTED (auto-generated token the user may not have edited),
    ///     VESTIGO_SETTINGS_PROTECTED (settings file exists but is unreadable before elevation),
    ///     VESTIGO_AUTH_UI_MODE (keep / replace / none when settings are protected),
    ///     VESTIGO_VALIDATE_TOKEN (1 when Next must reject an empty replace-token field),
    ///     VESTIGO_TLS_MODE / VESTIGO_TLS_UI_MODE / VESTIGO_TLS_CERT_PATH / VESTIGO_TLS_CERT_PASSWORD (hidden).
    /// </summary>
    public static class CustomActions
    {
        private const string RootsModeProperty = "VESTIGO_ROOTS_MODE";
        private const string RootsAccessProperty = "VESTIGO_ROOTS_ACCESS";
        private const string RootsAccessPrefillProperty = "VESTIGO_ROOTS_ACCESS_PREFILL";
        private const string RootsAccessExplicitProperty = "VESTIGO_ROOTS_ACCESS_EXPLICIT";
        private const string ErrorProperty = "VESTIGO_INPUT_ERROR";
        private const string WriteDataProperty = "VestigoWriteSettings";
        private const string DeployCredentialProviderProperty = "VestigoDeployCredentialProvider";
        private const string RemoveCredentialProviderProperty = "VestigoRemoveCredentialProvider";
        private const int MoveFileDelayUntilReboot = 4;

        private const string CompanyFolder = "Nefarius Software Solutions";
        private const string ProductFolder = "Vestigo";
        private const int MaxRelayCaBytes = 1024 * 1024;

        [CustomAction]
        public static ActionResult VestigoBrowseFile(Session session)
        {
            session[FileBrowseSpec.Selection] = string.Empty;
            string target = session[FileBrowseSpec.Target];
            FileBrowseSpec spec = FileBrowseSpec.For(target);
            if (spec == null) return ActionResult.Success;

            string current = session[target];
            IntPtr owner = GetForegroundWindow();
            string selected = null;
            bool failed = false;
            void ShowPicker()
            {
                try
                {
                    using (var dialog = new OpenFileDialog
                    {
                        Title = spec.Title, Filter = spec.Filter, CheckFileExists = true,
                        CheckPathExists = true, RestoreDirectory = true, DereferenceLinks = true,
                        AutoUpgradeEnabled = true, InitialDirectory = PickerDirectory(current)
                    })
                    {
                        if ((owner == IntPtr.Zero ? dialog.ShowDialog() : dialog.ShowDialog(new PickerOwner(owner))) == DialogResult.OK)
                            selected = dialog.FileName;
                    }
                }
                catch (Exception)
                {
                    // This callback can run on a worker thread; an escaping managed exception
                    // would terminate msiexec rather than return failure to the wizard.
                    failed = true;
                }
            }

            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
                ShowPicker();
            else
            {
                var picker = new Thread(ShowPicker);
                picker.SetApartmentState(ApartmentState.STA);
                picker.Start();
                picker.Join();
            }

            if (failed) session.Log("Could not open the Vestigo file picker.");
            if (selected != null) session[FileBrowseSpec.Selection] = selected;
            return ActionResult.Success;
        }

        private static string PickerDirectory(string path)
        {
            try
            {
                if (path.Length >= 3 && path[1] == ':' && (path[2] == '\\' || path[2] == '/') &&
                    new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Fixed)
                {
                    string directory = Path.GetDirectoryName(path);
                    if (Directory.Exists(directory)) return directory;
                }
            }
            catch (Exception ex) when (IsFileInputError(ex)) { }
            return string.Empty;
        }

        private sealed class PickerOwner(IntPtr handle) : IWin32Window
        {
            public IntPtr Handle => handle;
        }

        // net48 DTF uses WinForms; its managed API cannot retrieve the native MSI owner HWND.
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr GetForegroundWindow();

        // The net48 DTF project does not use the server's generated Win32 bindings.
        // The caller owns the stream/handle; the API writes at most capacity UTF-16 characters.
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path,
            uint capacity, uint flags);

        // Only published by the client-side wizard. The elevated action consumes bytes,
        // never the wizard's source path, even if the file is replaced after clicking Next.
        [CustomAction]
        public static ActionResult VestigoCaptureTunnelFiles(Session session)
        {
            var properties = new SessionProperties(session);
            foreach (string property in SettingsHandoff.TunnelFileInputs)
                session[SettingsHandoff.FileSnapshotProperty(property)] = string.Empty;

            foreach (string property in SettingsHandoff.TunnelFileInputs)
            {
                string path = SettingsHandoff.TunnelInput(properties, property).Trim();
                if (path.Length == 0 || path == "-") continue;
                try
                {
                    byte[] bytes = CaptureTunnelFile(property, path);
                    session[SettingsHandoff.FileSnapshotProperty(property)] = Convert.ToBase64String(bytes);
                }
                catch (Exception ex) when (IsFileInputError(ex))
                {
                    session[ErrorProperty] = "Cannot import the selected tunnel file (" + property +
                        "). Choose a readable file of the correct type on a fixed local drive, with no links.";
                    break;
                }
            }
            return ActionResult.Success;
        }

        private static bool IsFileInputError(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or
                NotSupportedException or System.Security.SecurityException;

        private static byte[] CaptureTunnelFile(string property, string path)
        {
            FileInfo file = LocalTunnelFile(path);
            int limit = TunnelFileLimit(property);
            using (FileStream stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read))
            using (BinaryReader reader = new BinaryReader(stream))
            {
                // Path checks before open provide early feedback but do not identify
                // the opened file if a directory entry changes in the meantime.
                string expected = @"\\?\" + file.FullName;
                var target = new StringBuilder(expected.Length + 1);
                uint length = GetFinalPathNameByHandleW(stream.SafeFileHandle, target, (uint)target.Capacity, 0);
                if (length == 0 || length >= target.Capacity ||
                    !string.Equals(expected, target.ToString(), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The opened file does not match the selected local path.");
                LocalTunnelFile(file.FullName);

                byte[] bytes = reader.ReadBytes(limit + 1);
                if (bytes.Length == 0 || bytes.Length > limit) throw new IOException();
                if (property == TunnelSettings.SecretFile)
                {
                    // Store the normalized credential, with no BOM or trailing newline.
                    string secret = DecodeTunnelText(bytes).TrimEnd('\r', '\n');
                    if (!TunnelSettings.ValidSecret(secret)) throw new FormatException();
                    return Encoding.ASCII.GetBytes(secret);
                }
                if (property == TunnelSettings.PairingCodeFile)
                    TunnelSettings.ValidatePairingCode(DecodeTunnelText(bytes).Trim());
                if (property == TunnelSettings.RelayCaCertPath)
                    return ReadRelayCaCertificate(bytes);
                return bytes;
            }
        }

        private static byte[] ReadRelayCaCertificate(byte[] bytes)
        {
            try
            {
                // Restrict input to a public certificate before constructing X509Certificate2:
                // the net48 constructor also accepts containers that may carry private keys.
                if (X509Certificate2.GetCertContentType(bytes) != X509ContentType.Cert)
                    throw new FormatException("Select an X.509 certificate in PEM or DER format.");
                using (var certificate = new X509Certificate2(bytes))
                    return certificate.RawData;
            }
            catch (global::System.Security.Cryptography.CryptographicException)
            {
                throw new FormatException("Select an X.509 certificate in PEM or DER format.");
            }
        }

        private static int TunnelFileLimit(string property) => property == TunnelSettings.RelayCaCertPath
            ? MaxRelayCaBytes : property == TunnelSettings.PairingCodeFile ? 8195 : 261;

        private static string DecodeTunnelText(byte[] bytes)
        {
            try { return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
            catch (DecoderFallbackException) { throw new FormatException("Tunnel credential files must be UTF-8."); }
        }

        private static FileInfo LocalTunnelFile(string path)
        {
            if (path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':' ||
                (path[2] != '\\' && path[2] != '/') || path.IndexOf(':', 2) >= 0)
                throw new IOException();
            string full = Path.GetFullPath(path);
            if (new DriveInfo(Path.GetPathRoot(full)).DriveType != DriveType.Fixed) throw new IOException();
            var file = new FileInfo(full);
            var parents = new Stack<DirectoryInfo>();
            for (DirectoryInfo parent = file.Directory; parent != null; parent = parent.Parent)
                parents.Push(parent);
            foreach (DirectoryInfo parent in parents)
                if ((parent.Attributes & System.IO.FileAttributes.ReparsePoint) != 0) throw new IOException();
            if ((file.Attributes & (System.IO.FileAttributes.ReparsePoint | System.IO.FileAttributes.Directory)) != 0)
                throw new IOException();
            return file;
        }

        /// <summary>
        ///     Immediate, before LaunchConditions. Sets VESTIGO_X64_ASPNET10 when the 32-bit-view x64
        ///     AspNetCore.App and NETCore.App sharedfx keys both have a 10.0.x value name and the
        ///     highest NETCore patch is at least the highest ASP.NET Core patch. Never fails the install.
        /// </summary>
        [CustomAction]
        public static ActionResult VestigoDetectX64AspNet10(Session session)
        {
            try
            {
                string[] aspNetNames = ReadX64SharedFxValueNames(AspNetRuntimePrerequisite.RegistryKey);
                string[] netCoreNames = ReadX64SharedFxValueNames(AspNetRuntimePrerequisite.NetCoreRegistryKey);
                if (AspNetRuntimePrerequisite.HasCompatibleRuntimes(aspNetNames, netCoreNames))
                {
                    session[AspNetRuntimePrerequisite.RegistryProperty] = "1";
                }
                else
                {
                    LogMissingRuntimes(session, aspNetNames, netCoreNames);
                }
            }
            catch (Exception ex)
            {
                session.Log("Could not detect x64 ASP.NET 10: " + ex.GetType().Name + ": " + ex.Message);
            }

            return ActionResult.Success;
        }

        private static void LogMissingRuntimes(Session session, string[] aspNetNames, string[] netCoreNames)
        {
            bool aspNetPresent = AspNetRuntimePrerequisite.HasCompatibleRuntime(aspNetNames);
            bool netCorePresent = AspNetRuntimePrerequisite.HasCompatibleRuntime(netCoreNames);
            if (!aspNetPresent)
            {
                session.Log("x64 Microsoft.AspNetCore.App 10.0.x is not installed.");
            }

            if (!netCorePresent)
            {
                session.Log("x64 Microsoft.NETCore.App 10.0.x is not installed.");
            }

            if (aspNetPresent && netCorePresent)
            {
                session.Log(
                    "x64 Microsoft.NETCore.App 10.0.x is older than Microsoft.AspNetCore.App 10.0.x.");
            }
        }

        private static string[] ReadX64SharedFxValueNames(string key)
        {
            using (RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
            using (RegistryKey opened = baseKey.OpenSubKey(key))
            {
                return opened == null ? Array.Empty<string>() : opened.GetValueNames();
            }
        }

        /// <summary>
        ///     Immediate, early in both sequences. Fills the VESTIGO_* properties from explicit values, the existing
        ///     settings file, and defaults (any address with a token). A silent install with invalid values fails here.
        /// </summary>
        [CustomAction]
        public static ActionResult VestigoLoadSettings(Session session)
        {
            try
            {
                SettingsFileRead file = ReadSettingsFile();
                bool isUpgrade = IsUpgrade(session);
                SessionProperties properties = new SessionProperties(session);
                SettingsHandoff.Load(
                    properties,
                    file.State == SettingsFileState.Protected ? null : file.Json,
                    file.State == SettingsFileState.Protected,
                    isUpgrade,
                    IsInstalled(session),
                    null);

                bool accessExplicit = AccessIsExplicit(session);
                PublishRoots(
                    session,
                    RootSettings.Resolve(
                        session[RootsModeProperty],
                        session[RootsAccessProperty],
                        RootSettings.ReadExisting(file.Json),
                        isUpgrade,
                        accessExplicit),
                    accessExplicit);

                // Carry existing module choices into the feature tree (Level conditions read these properties).
                foreach (KeyValuePair<string, bool> state in ModuleSelection.ReadExisting(file.Json))
                {
                    ModuleDefinition module = ModuleSelection.Find(state.Key);
                    if (module != null && string.IsNullOrWhiteSpace(session[module.PropertyName]))
                    {
                        session[module.PropertyName] = state.Value ? "1" : "0";
                    }
                }

                session.Log(SettingsHandoff.Describe(properties));
                return ActionResult.Success;
            }
            catch (ArgumentException ex)
            {
                session.Log("Invalid Vestigo install settings: " + ex.Message);
                using (Record record = new Record(0))
                {
                    record.FormatString = "Invalid Vestigo settings: " + ex.Message;
                    session.Message(InstallMessage.Error | (InstallMessage)0x10 /* MB_ICONERROR */, record);
                }

                return ActionResult.Failure;
            }
        }

        /// <summary>
        ///     Immediate, called by each dialog's Next button. Validates the listen, auth, port, and token properties.
        ///     Problems are reported through VESTIGO_INPUT_ERROR; it never fails the install.
        /// </summary>
        [CustomAction]
        public static ActionResult VestigoApplyUiChoice(Session session)
        {
            session[ErrorProperty] = string.Empty;
            try
            {
                SettingsFileRead file = ReadSettingsFile();
                bool isUpgrade = IsUpgrade(session);
                SessionProperties properties = new SessionProperties(session);
                SettingsHandoff.Apply(
                    properties,
                    file.State == SettingsFileState.Protected ? null : file.Json,
                    file.State == SettingsFileState.Protected,
                    isUpgrade,
                    IsInstalled(session));
                if (!string.IsNullOrEmpty(session[ErrorProperty]))
                {
                    return ActionResult.Success;
                }

                bool accessExplicit = AccessIsExplicit(session);
                PublishRoots(
                    session,
                    RootSettings.Resolve(
                        session[RootsModeProperty],
                        session[RootsAccessProperty],
                        RootSettings.ReadExisting(file.Json),
                        isUpgrade,
                        accessExplicit),
                    accessExplicit);
                session.Log(SettingsHandoff.Describe(properties));
            }
            catch (ArgumentException ex)
            {
                session[ErrorProperty] = ex.Message;
            }

            return ActionResult.Success;
        }

        /// <summary>
        ///     Immediate, in the execute sequence before the deferred write. Packs the chosen values into the deferred
        ///     action's CustomActionData property, which is listed in MsiHiddenProperties.
        /// </summary>
        [CustomAction]
        public static ActionResult VestigoPrepareWriteSettings(Session session)
        {
            try
            {
                Dictionary<string, string> values = SettingsHandoff.Prepare(
                    new SessionProperties(session),
                    IsUpgrade(session),
                    IsInstalled(session),
                    ModuleSelection.Serialize(ReadFeatureStates(session)));
                CustomActionData data = new CustomActionData();
                foreach (KeyValuePair<string, string> pair in values)
                {
                    data[pair.Key] = pair.Value ?? string.Empty;
                }

                session[WriteDataProperty] = data.ToString();
                return ActionResult.Success;
            }
            catch (Exception ex)
            {
                session.Log("Could not prepare Vestigo settings: " + ex.GetType().Name + ": " + ex.Message);
                return ActionResult.Failure;
            }
        }

        /// <summary>
        ///     Deferred, elevated, before StartServices. Merges Vestigo:ListenAddress, ListenPort, ApiTokens,
        ///     VolumeRoots, VolumeRootAccess, Modules, Software:AllowUninstall, ScheduledTasks:AllowChanges, Audio:AllowSetDefault,
        ///     System:AllowBootConfigurationChanges, System:AllowUacChanges, System:AllowReboot,
        ///     System:AllowAutoLogonChanges, System:AllowInteractiveLogon, and Desktop:AllowScreenshots into the ProgramData
        ///     appsettings.json, keeping every other key, as UTF-8 without BOM readable only by SYSTEM and Administrators.
        /// </summary>
        [CustomAction]
        public static ActionResult VestigoWriteSettings(Session session)
        {
            var imported = new List<string>();
            bool published = false;
            string stagedSettings = null;
            try
            {
                // First, so reparse points are rejected before any settings-file read or write.
                SecureStateDirectories(session);
                CustomActionData data = session.CustomActionData;
                string path = SettingsFilePath();
                string current = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
                ExistingSettings existing = ListenSettings.ReadExisting(current);
                IDictionary<string, string> handoff = ReadActionData(data);
                ResolvedSettings resolved = SettingsHandoff.ResolveWrite(handoff, existing);
                IDictionary<string, bool> modules = ModuleSelection.Parse(data["Modules"]);
                ResolvedRootSettings roots = RootSettings.Resolve(
                    data["RootsMode"],
                    data["RootsAccess"],
                    RootSettings.ReadExisting(current),
                    accessIsExplicit: data["RootsAccessExplicit"] == "1");
                ResolvedTlsSettings tls = SettingsHandoff.ResolveTlsWrite(handoff, TlsSettings.ReadExisting(current));
                JsonObject savedTunnel = TunnelSettings.ReadExisting(current);
                bool wizardFiles = handoff[SettingsHandoff.DataTunnelWizardFiles] == "1";
                JsonObject tunnel = SettingsHandoff.ResolveTunnelWrite(handoff, savedTunnel, resolved,
                    wizardFiles
                        ? _ => DecodeTunnelText(ReadSnapshot(handoff, TunnelSettings.PairingCodeFile)).Trim()
                        : (Func<string, string>)ReadProtectedPairingCode);
                string tunnelDirectory = Path.Combine(Path.GetDirectoryName(path), "tunnel");
                if (wizardFiles)
                {
                    SettingsHandoff.ImportWizardTunnelFiles(tunnel, property =>
                    {
                        byte[] bytes = ReadSnapshot(handoff, property);
                        bool secret = property == TunnelSettings.SecretFile;
                        if (secret && !TunnelSettings.ValidSecret(DecodeTunnelText(bytes)))
                            throw new ArgumentException("The selected file does not contain a valid relay agent secret.");
                        string name = (secret ? "agent-" : "relay-ca-") + Guid.NewGuid().ToString("N") +
                            (secret ? ".txt" : ".cer");
                        string destination = Path.Combine(tunnelDirectory, name);
                        imported.Add(destination);
                        WriteSecureFile(destination, bytes);
                        return destination;
                    });
                }

                string merged;
                try
                {
                    merged = ListenSettings.Merge(current, resolved, modules, roots, tls, tunnel);
                }
                catch (FormatException ex)
                {
                    string backup = path + ".bak-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                    session.Log("Existing settings file is not valid JSON (" + ex.Message + "). Keeping it as " + backup + ".");
                    WriteSecureFile(backup, File.ReadAllBytes(path));
                    merged = ListenSettings.Merge(null, resolved, modules, roots, tls, tunnel);
                }

                stagedSettings = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                WriteSecureFile(stagedSettings, new UTF8Encoding(false).GetBytes(merged));
                if (File.Exists(path)) File.Replace(stagedSettings, path, null);
                else File.Move(stagedSettings, path);
                published = true;
                SecureFile(path);
                RemoveReplacedTunnelFiles(savedTunnel, tunnel, tunnelDirectory);
                session.Log("Wrote Vestigo settings to " + path + " (listen=" + resolved.ListenMode + ", auth=" + resolved.AuthMode +
                            ", port=" + resolved.Port + ", tls=" + (tls.Keep ? "keep" : tls.Mode) + ", roots=" + roots.Mode + ", access=" + roots.Access + ").");
                try
                {
                    using (WindowsFirewallRuleStore store = new WindowsFirewallRuleStore())
                    {
                        if (SaveFirewallRollback(store, session))
                        {
                            FirewallRuleSync.Sync(resolved, store, message => session.Log(message));
                        }
                    }
                }
                catch (Exception firewallEx)
                {
                    session.Log("Could not update the Windows Firewall rule: " + FirewallRuleSync.FormatError(firewallEx));
                }

                return ActionResult.Success;
            }
            catch (Exception ex)
            {
                session.Log("Could not write Vestigo settings: " + ex.GetType().Name + ": " + ex.Message);
                return ActionResult.Failure;
            }
            finally
            {
                if (!published)
                {
                    if (stagedSettings != null) TryDeleteImportedFile(stagedSettings);
                    foreach (string file in imported) TryDeleteImportedFile(file);
                }
            }
        }

        private static byte[] ReadSnapshot(IDictionary<string, string> data, string property)
        {
            string value = data[SettingsHandoff.FileSnapshotProperty(property)];
            int limit = TunnelFileLimit(property);
            if (value.Length == 0 || value.Length > ((limit + 2) / 3) * 4)
                throw new ArgumentException("Re-select the tunnel file in the wizard before installing.");
            try
            {
                byte[] bytes = Convert.FromBase64String(value);
                if (bytes.Length == 0 || bytes.Length > limit) throw new FormatException();
                return bytes;
            }
            catch (FormatException)
            {
                throw new ArgumentException("Re-select the tunnel file in the wizard before installing.");
            }
        }

        private static void RemoveReplacedTunnelFiles(JsonObject saved, JsonObject patch, string directory)
        {
            if (saved == null) return;
            foreach (string key in new[] { "AgentSecretFile", "RelayCaCertPath" })
            {
                if (!patch.TryGetPropertyValue(key, out JsonNode replacement)) continue;
                string old = TunnelSettings.ReadPrefill(saved, key);
                if (old == null || string.Equals(old, replacement.StringValue(), StringComparison.OrdinalIgnoreCase))
                    continue;
                string stem = key == "AgentSecretFile" ? "agent-" : "relay-ca-";
                string ext = key == "AgentSecretFile" ? ".txt" : ".cer";
                if (!old.StartsWith(directory + Path.DirectorySeparatorChar + stem, StringComparison.OrdinalIgnoreCase) ||
                    !old.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    continue;
                int start = directory.Length + 1 + stem.Length;
                if (old.Length == start + 32 + ext.Length &&
                    Guid.TryParseExact(old.Substring(start, 32), "N", out _))
                    TryDeleteImportedFile(old);
            }
        }

        private static void TryDeleteImportedFile(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (IsFileInputError(ex)) { }
        }

        private static string ReadProtectedPairingCode(string path)
        {
            try
            {
                string fullPath = Path.GetFullPath(path);
                if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || fullPath.IndexOf(':', 2) >= 0 ||
                    new DriveInfo(Path.GetPathRoot(fullPath)).DriveType != DriveType.Fixed)
                    throw new IOException();

                SecurityIdentifier system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                SecurityIdentifier administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                FileInfo file = new FileInfo(fullPath);
                var parents = new Stack<DirectoryInfo>();
                for (DirectoryInfo parent = file.Directory; parent != null; parent = parent.Parent)
                    parents.Push(parent);
                // Check top-down before descending through each directory.
                while (parents.Count != 0)
                {
                    DirectoryInfo parent = parents.Pop();
                    if ((parent.Attributes & System.IO.FileAttributes.ReparsePoint) != 0 ||
                        !IsTrustedPairingDirectory(parent.GetAccessControl(), parents.Count == 0))
                        throw new IOException();
                }
                if ((file.Attributes & (System.IO.FileAttributes.ReparsePoint | System.IO.FileAttributes.Directory)) != 0)
                    throw new IOException();

                using (FileStream stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    FileSecurity security = stream.GetAccessControl();
                    if (!IsTrustedOwner(security, system, administrators) || !HasDiscretionaryAcl(security) || stream.Length > 8195 ||
                        security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                            .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                                         !rule.IdentityReference.Equals(system) && !rule.IdentityReference.Equals(administrators)))
                        throw new IOException();

                    // Bound the read even when the file is concurrently modified. The parser sees only one code.
                    using (StreamReader reader = new StreamReader(stream, new UTF8Encoding(false, true), false))
                    {
                        char[] buffer = new char[8193];
                        int count = reader.ReadBlock(buffer, 0, buffer.Length);
                        if (count == buffer.Length) throw new IOException();
                        return new string(buffer, 0, count).Trim().TrimStart('\uFEFF');
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is ArgumentException || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
                throw new ArgumentException("Cannot read the tunnel pairing-code file. Use a local UTF-8 file owned by and accessible only to Administrators and SYSTEM, in a directory path protected from untrusted changes.");
            }
        }

        // Match the server's executable-path trust policy: higher ancestors may allow
        // creating unrelated entries, but must not allow replacing the next component.
        private static bool IsTrustedPairingDirectory(DirectorySecurity security, bool immediateParent)
        {
            bool TrustedSid(string sid) => sid == "S-1-5-18" || sid == "S-1-5-32-544" ||
                sid == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller
            if (!(security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner) ||
                !TrustedSid(owner.Value) || !HasDiscretionaryAcl(security))
                return false;

            FileSystemRights dangerous = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            if (immediateParent)
                dangerous |= FileSystemRights.WriteData | FileSystemRights.AppendData;

            return !security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                             (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                             (rule.FileSystemRights & dangerous) != 0 &&
                             !TrustedSid(rule.IdentityReference.Value) && rule.IdentityReference.Value != "S-1-3-0"); // CREATOR OWNER
        }

        private static bool HasDiscretionaryAcl(FileSystemSecurity security) =>
            new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl != null;

        /// <summary>
        ///     Deferred, elevated, before RemoveFiles on a real uninstall. Major upgrade skips this and lets the new product's
        ///     settings write recreate the rule from the preserved listen address and port. Failure is logged and does not
        ///     block uninstall.
        /// </summary>
        [CustomAction]
        public static ActionResult VestigoRemoveFirewallRule(Session session)
        {
            try
            {
                using (WindowsFirewallRuleStore store = new WindowsFirewallRuleStore())
                {
                    if (SaveFirewallRollback(store, session))
                    {
                        FirewallRuleSync.Remove(store, message => session.Log(message));
                    }
                }
            }
            catch (Exception ex)
            {
                session.Log("Could not remove the Windows Firewall rule: " + FirewallRuleSync.FormatError(ex));
            }

            return ActionResult.Success;
        }

        /// <summary>
        ///     Rollback, elevated. Restores the firewall rules recorded immediately before the install or uninstall change.
        ///     A missing snapshot means this transaction did not change the rule.
        /// </summary>
        [CustomAction]
        public static ActionResult VestigoRollbackFirewallRule(Session session)
        {
            try
            {
                string path = FirewallRollbackPath();
                if (!File.Exists(path))
                {
                    session.Log("No firewall rollback snapshot.");
                    return ActionResult.Success;
                }

                string text = File.ReadAllText(path, Encoding.UTF8);
                using (WindowsFirewallRuleStore store = new WindowsFirewallRuleStore())
                {
                    FirewallRuleSync.Restore(FirewallRuleSync.Deserialize(text), store, message => session.Log(message));
                }

                File.Delete(path);
            }
            catch (Exception ex)
            {
                session.Log("Could not restore the Windows Firewall rule: " + FirewallRuleSync.FormatError(ex));
            }

            return ActionResult.Success;
        }

        /// <summary>Commit, elevated. Drops the firewall rollback snapshot after the transaction succeeds.</summary>
        [CustomAction]
        public static ActionResult VestigoCommitFirewallRule(Session session)
        {
            try
            {
                string path = FirewallRollbackPath();
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                session.Log("Could not delete the firewall rollback snapshot: " + ex.GetType().Name + ": " + ex.Message);
            }

            return ActionResult.Success;
        }

        /// <summary>
        ///     Immediate. Packs INSTALLDIR and whether this is a major-upgrade removal for the deferred Credential Provider actions.
        /// </summary>
        [CustomAction]
        public static ActionResult VestigoPrepareCredentialProvider(Session session)
        {
            try
            {
                CustomActionData data = new CustomActionData();
                data["InstallDir"] = session["INSTALLDIR"];
                data["Upgrading"] = string.IsNullOrWhiteSpace(session["UPGRADINGPRODUCTCODE"]) ? "0" : "1";
                string packed = data.ToString();
                session[DeployCredentialProviderProperty] = packed;
                session[RemoveCredentialProviderProperty] = packed;
                return ActionResult.Success;
            }
            catch (Exception ex)
            {
                session.Log("Could not prepare Credential Provider action: " + ex.GetType().Name + ": " + ex.Message);
                return ActionResult.Failure;
            }
        }

        /// <summary>
        ///     Deferred. Copies the staged Credential Provider to a hash-suffixed live path and updates InprocServer32.
        ///     An unchanged hash leaves a LogonUI-mapped DLL untouched so upgrades stay reboot-free.
        /// </summary>
        [CustomAction]
        public static ActionResult VestigoDeployCredentialProvider(Session session)
        {
            try
            {
                CustomActionData data = session.CustomActionData;
                string installDir = data["InstallDir"];
                WindowsCredentialProviderStore store = new WindowsCredentialProviderStore();
                CredentialProviderDeployResult result = CredentialProviderDeployment.Deploy(installDir, store);
                session.Log("Credential Provider deploy " + result.Action + " live=" + result.LivePath +
                            " registration=" + result.RegistrationUpdated +
                            " leftover=" + result.LeftoverLocked.Count);
                return ActionResult.Success;
            }
            catch (Exception ex)
            {
                session.Log("Could not deploy Credential Provider: " + ex.GetType().Name + ": " + ex.Message);
                return ActionResult.Failure;
            }
        }

        /// <summary>
        ///     Deferred. Unregisters the Credential Provider and best-effort deletes live DLLs. Skipped during a major upgrade.
        ///     A locked live file is scheduled for deletion at the next reboot without forcing one.
        /// </summary>
        [CustomAction]
        public static ActionResult VestigoRemoveCredentialProvider(Session session)
        {
            try
            {
                CustomActionData data = session.CustomActionData;
                string installDir = data["InstallDir"];
                bool upgrading = data["Upgrading"] == "1";
                WindowsCredentialProviderStore store = new WindowsCredentialProviderStore();
                CredentialProviderDeployResult result = CredentialProviderDeployment.Remove(installDir, upgrading, store);
                foreach (string leftover in result.LeftoverLocked)
                {
                    if (MoveFileEx(leftover, null, MoveFileDelayUntilReboot))
                    {
                        session.Log("Scheduled locked Credential Provider DLL for delete on reboot: " + leftover);
                    }
                    else
                    {
                        session.Log("Could not schedule delete for locked Credential Provider DLL: " + leftover);
                    }
                }

                session.Log("Credential Provider remove " + result.Action + " leftover=" + result.LeftoverLocked.Count);
                return ActionResult.Success;
            }
            catch (Exception ex)
            {
                session.Log("Could not remove Credential Provider: " + ex.GetType().Name + ": " + ex.Message);
                return ActionResult.Failure;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(string existingFileName, string newFileName, int flags);

        /// <summary>
        ///     A module is enabled when its feature will be installed locally; when the request state is unknown the
        ///     current state decides (repair and modify keep untouched features as they are). DesktopScreenshots is
        ///     omitted when it is a new, unselected feature so an unelevated upgrade does not write AllowScreenshots=false.
        ///     A VESTIGO_MOD_* property that was supplied as 0 is an explicit removal even when the request stays Absent.
        /// </summary>
        private static IDictionary<string, bool> ReadFeatureStates(Session session)
        {
            Dictionary<string, bool> states = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (ModuleDefinition module in ModuleSelection.All)
            {
                try
                {
                    FeatureInfo feature = session.Features[module.Name];
                    InstallState request = feature.RequestState;
                    bool currentlyInstalled = feature.CurrentState == InstallState.Local;
                    string propertyValue = session[module.PropertyName];
                    bool requestStateKnown = request != InstallState.Unknown &&
                                             request != InstallState.Default &&
                                             request != InstallState.NotUsed;
                    // Supplied includes "0". An unknown request still falls back to the installed state.
                    bool requestIsExplicit = requestStateKnown &&
                                             ModuleSelection.IsExplicitFeatureRequest(
                                                 currentlyInstalled,
                                                 request == InstallState.Absent,
                                                 !string.IsNullOrEmpty(propertyValue) ? propertyValue : null);
                    if (!ModuleSelection.ShouldWriteFeatureState(module.Name, requestIsExplicit, currentlyInstalled))
                    {
                        continue;
                    }

                    if (!requestIsExplicit)
                    {
                        request = feature.CurrentState;
                    }

                    states[module.Name] = request == InstallState.Local;
                }
                catch (InstallerException ex)
                {
                    session.Log("Could not read feature " + module.Name + ": " + ex.Message);
                }
            }

            return states;
        }

        private static string FirewallRollbackPath()
        {
            return Path.Combine(Path.GetTempPath(), "Vestigo-firewall-rule-rollback.txt");
        }

        /// <summary>
        ///     Records the current Vestigo firewall rules before changing them. A failed write deletes a stale snapshot so a
        ///     later rollback cannot restore the wrong rule. Returns false, without changing anything, when the existing rules
        ///     could not be fully enumerated: a partial snapshot would make a rollback drop the rules it missed.
        /// </summary>
        private static bool SaveFirewallRollback(IFirewallRuleStore store, Session session)
        {
            string path = FirewallRollbackPath();
            try
            {
                IReadOnlyList<FirewallRuleRecord> rules = FirewallRuleSync.FindWithRetry(store, FirewallRuleSync.RuleName, out bool complete);
                if (!complete)
                {
                    DeleteStaleSnapshot(path, session);
                    session.Log("The Vestigo firewall rules could not be fully enumerated, so no rollback snapshot was recorded and the " +
                                "rule is left unchanged; repair the installation to retry.");
                    return false;
                }

                File.WriteAllText(path, FirewallRuleSync.Serialize(rules), new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                session.Log("Could not record the firewall rule for rollback: " + ex.GetType().Name + ": " + ex.Message);
                DeleteStaleSnapshot(path, session);
            }

            return true;
        }

        private static void DeleteStaleSnapshot(string path, Session session)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception deleteEx)
            {
                session.Log("Could not delete a stale firewall rollback snapshot: " + deleteEx.GetType().Name + ": " + deleteEx.Message);
            }
        }

        /// <summary>True when FindRelatedProducts flagged an older version (set before AppSearch in both sequences).</summary>
        private static bool IsUpgrade(Session session)
        {
            return !string.IsNullOrWhiteSpace(session["WIX_UPGRADE_DETECTED"]);
        }

        /// <summary>Set to the product code when this product is already installed (repair and modify).</summary>
        private static bool IsInstalled(Session session)
        {
            return !string.IsNullOrWhiteSpace(session["Installed"]);
        }

        private static Dictionary<string, string> ReadActionData(CustomActionData data)
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in SettingsHandoff.WriteDataKeys)
            {
                map[key] = data[key];
            }

            return map;
        }

        private static void PublishRoots(Session session, ResolvedRootSettings roots, bool accessExplicit)
        {
            if (string.IsNullOrWhiteSpace(session[RootsAccessPrefillProperty]))
            {
                session[RootsAccessPrefillProperty] = roots.Access;
            }

            session[RootsModeProperty] = roots.Mode;
            session[RootsAccessProperty] = roots.Access;
            session[RootsAccessExplicitProperty] = accessExplicit ? "1" : "0";
        }

        private static bool AccessIsExplicit(Session session)
        {
            return SettingsHandoff.AccessIsExplicit(new SessionProperties(session));
        }

        private static string SettingsFilePath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                CompanyFolder,
                ProductFolder,
                "appsettings.json");
        }

        /// <summary>
        ///     Distinguishes a missing settings file from one that exists but cannot be read before elevation.
        ///     <see cref="File.Exists" /> is not used: it returns false on <c>ERROR_ACCESS_DENIED</c>.
        /// </summary>
        private static SettingsFileRead ReadSettingsFile()
        {
            string path = SettingsFilePath();
            try
            {
                return new SettingsFileRead(SettingsFileState.Found, File.ReadAllText(path, Encoding.UTF8));
            }
            catch (UnauthorizedAccessException)
            {
                return SettingsFileRead.Protected;
            }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                return SettingsFileRead.Missing;
            }
            catch (IOException)
            {
                try
                {
                    string directory = Path.GetDirectoryName(path);
                    return !string.IsNullOrEmpty(directory) && Directory.Exists(directory)
                        ? SettingsFileRead.Protected
                        : SettingsFileRead.Missing;
                }
                catch (UnauthorizedAccessException)
                {
                    return SettingsFileRead.Protected;
                }
            }
        }

        private enum SettingsFileState
        {
            Missing,
            Protected,
            Found
        }

        private sealed class SettingsFileRead
        {
            public static readonly SettingsFileRead Missing = new SettingsFileRead(SettingsFileState.Missing, null);
            public static readonly SettingsFileRead Protected = new SettingsFileRead(SettingsFileState.Protected, null);

            public SettingsFileRead(SettingsFileState state, string json)
            {
                State = state;
                Json = json;
            }

            public SettingsFileState State { get; }

            public string Json { get; }
        }

        /// <summary>Creates the file with the restricted ACL already applied, so the token is never readable by others.</summary>
        private static void WriteSecureFile(string path, byte[] content)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            using (FileStream stream = new FileStream(
                       path,
                       FileMode.CreateNew,
                       FileSystemRights.WriteData | FileSystemRights.ReadPermissions | FileSystemRights.ChangePermissions,
                       FileShare.None,
                       4096,
                       FileOptions.None,
                       RestrictedSecurity()))
            {
                stream.Write(content, 0, content.Length);
            }
        }

        /// <summary>
        ///     Creates (or re-secures on upgrade) the ProgramData state tree (settings, logs, spool, symcache, traces,
        ///     tls, and spool\helper) with a protected SYSTEM + Administrators DACL and fails the install when a component is
        ///     a reparse point. A stale spool\helper with an untrusted owner or ACL is replaced only when it holds nothing
        ///     but Vestigo's per-run scratch files; otherwise the install fails naming the path and reason.
        ///     The company folder's ACL is always reset; an untrusted owner is logged and replaced. Other Nefarius
        ///     products' subfolders are left alone.
        /// </summary>
        private static void SecureStateDirectories(Session session)
        {
            string company = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                CompanyFolder);
            string product = Path.Combine(company, ProductFolder);
            string tunnel = Path.Combine(product, "tunnel");
            string[] managed =
            {
                product,
                Path.Combine(product, "logs"),
                Path.Combine(product, "spool"),
                Path.Combine(product, "symcache"),
                Path.Combine(product, "traces"),
                Path.Combine(product, "tls"),
                tunnel
            };

            foreach (string existing in new[] { company }.Concat(managed))
            {
                if (Directory.Exists(existing) && (File.GetAttributes(existing) & System.IO.FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException("'" + existing + "' is a reparse point; refusing to use it for Vestigo state.");
                }
            }
            if (Directory.Exists(tunnel) && !IsTrustedPairingDirectory(new DirectoryInfo(tunnel).GetAccessControl(), true))
                throw new InvalidOperationException("The existing Vestigo tunnel directory is not protected from untrusted changes.");

            // Before any ACL below is rewritten: SetAccessControl on a parent propagates to unprotected children, which
            // would hand a stale spool\helper (untrusted owner, inherited ACL) trust it has not earned. Refusals carry
            // the exact path and reason and fail the install before the service starts.
            string spool = Path.Combine(product, "spool");
            WindowsHelperDirectoryStore helperStore = new WindowsHelperDirectoryStore(session.Log);
            HelperDirectoryState helperState = HelperDirectoryProvisioning.Prepare(spool, helperStore);

            SecurityIdentifier administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            SecurityIdentifier system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

            if (!Directory.Exists(company))
            {
                new DirectoryInfo(company).Create(CompanyFolderSecurity(system, administrators));
            }
            else
            {
                DirectoryInfo companyInfo = new DirectoryInfo(company);
                if (!IsTrustedOwner(companyInfo.GetAccessControl(), system, administrators))
                {
                    session.Log("Taking ownership of '" + company + "' (untrusted owner).");
                }

                companyInfo.SetAccessControl(CompanyFolderSecurity(system, administrators));
            }

            foreach (string directory in managed)
            {
                DirectorySecurity security = StateDirectorySecurity(system, administrators);
                DirectoryInfo info = new DirectoryInfo(directory);
                if (!info.Exists)
                {
                    info.Create(security);
                }
                else
                {
                    info.SetAccessControl(security);
                }
            }

            HelperDirectoryProvisioning.Complete(spool, helperStore, helperState);

            session.Log("Secured Vestigo state directories under " + product + ".");
        }

        private static bool IsTrustedOwner(FileSystemSecurity security, SecurityIdentifier system, SecurityIdentifier administrators)
        {
            SecurityIdentifier owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return owner != null && (owner.Equals(system) || owner.Equals(administrators));
        }

        private static DirectorySecurity StateDirectorySecurity(SecurityIdentifier system, SecurityIdentifier administrators)
        {
            DirectorySecurity security = new DirectorySecurity();
            security.SetOwner(administrators);
            security.SetAccessRuleProtection(true, false);
            InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            return security;
        }

        private static DirectorySecurity CompanyFolderSecurity(SecurityIdentifier system, SecurityIdentifier administrators)
        {
            DirectorySecurity security = StateDirectorySecurity(system, administrators);
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));
            return security;
        }

        private static void SecureFile(string path)
        {
            new FileInfo(path).SetAccessControl(RestrictedSecurity());
        }

        private static FileSecurity RestrictedSecurity()
        {
            FileSecurity security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            return security;
        }

        private sealed class WindowsCredentialProviderStore : ICredentialProviderStore
        {
            public bool Exists(string path)
            {
                return File.Exists(path) || Directory.Exists(path);
            }

            public bool IsReparsePoint(string path)
            {
                if (File.Exists(path))
                {
                    return (File.GetAttributes(path) & System.IO.FileAttributes.ReparsePoint) != 0;
                }

                if (Directory.Exists(path))
                {
                    return (new DirectoryInfo(path).Attributes & System.IO.FileAttributes.ReparsePoint) != 0;
                }

                return false;
            }

            public byte[] ReadAllBytes(string path)
            {
                return File.ReadAllBytes(path);
            }

            public void CreateDirectory(string path)
            {
                Directory.CreateDirectory(path);
            }

            public void WriteAllBytes(string path, byte[] content)
            {
                File.WriteAllBytes(path, content);
                FileInfo info = new FileInfo(path);
                info.SetAccessControl(RestrictedSecurity());
            }

            public bool TryDelete(string path)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }

                    return true;
                }
                catch (IOException)
                {
                    return false;
                }
                catch (UnauthorizedAccessException)
                {
                    return false;
                }
            }

            public IReadOnlyList<string> EnumerateFiles(string directory, string pattern)
            {
                if (!Directory.Exists(directory))
                {
                    return Array.Empty<string>();
                }

                return Directory.GetFiles(directory, pattern);
            }

            public string ReadInprocServer32()
            {
                using (RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey key = machine.OpenSubKey(CredentialProviderDeployment.InprocServer32Key, false))
                {
                    object value = key == null ? null : key.GetValue(null);
                    string path = value as string;
                    return string.IsNullOrWhiteSpace(path) ? null : path;
                }
            }

            public void WriteRegistration(string dllPath)
            {
                using (RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                {
                    using (RegistryKey clsid = machine.CreateSubKey(CredentialProviderDeployment.ClassesClsidKey))
                    {
                        clsid.SetValue(null, "Vestigo Credential Provider", RegistryValueKind.String);
                    }

                    using (RegistryKey inproc = machine.CreateSubKey(CredentialProviderDeployment.InprocServer32Key))
                    {
                        inproc.SetValue(null, dllPath, RegistryValueKind.String);
                        inproc.SetValue("ThreadingModel", "Apartment", RegistryValueKind.String);
                    }

                    using (RegistryKey provider = machine.CreateSubKey(CredentialProviderDeployment.CredentialProvidersKey))
                    {
                        provider.SetValue(null, "Vestigo Credential Provider", RegistryValueKind.String);
                    }
                }
            }

            public void DeleteRegistration()
            {
                using (RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                {
                    TryDeleteSubKey(machine, CredentialProviderDeployment.ClassesClsidKey);
                    TryDeleteSubKey(machine, CredentialProviderDeployment.CredentialProvidersKey);
                }
            }

            private static void TryDeleteSubKey(RegistryKey machine, string path)
            {
                try
                {
                    machine.DeleteSubKeyTree(path);
                }
                catch (ArgumentException)
                {
                }
            }
        }

        private sealed class SessionProperties : IInstallerProperties
        {
            private readonly Session _session;

            public SessionProperties(Session session)
            {
                _session = session;
            }

            public string Get(string name)
            {
                return _session[name] ?? string.Empty;
            }

            public void Set(string name, string value)
            {
                _session[name] = value ?? string.Empty;
            }
        }
    }
}