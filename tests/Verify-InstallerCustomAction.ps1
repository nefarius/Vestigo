#requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    throw 'Run with Windows PowerShell (powershell.exe), so the payload is tested on .NET Framework rather than .NET.'
}

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectDir = Join-Path $repoRoot 'installer/Vestigo.Installer.Actions'
$project = Join-Path $projectDir 'Vestigo.Installer.Actions.csproj'
& dotnet build $project -c $Configuration -m:1 -p:UseSharedCompilation=false -v minimal
if ($LASTEXITCODE -ne 0) { throw 'Custom-action build failed.' }

$toolsDir = (& dotnet msbuild $project -nologo -getProperty:MakeSfxCAPath).Trim()
if ($LASTEXITCODE -ne 0) { throw 'Could not locate the restored DTF packaging tools.' }
[void][Reflection.Assembly]::LoadFrom((Join-Path $toolsDir 'WixToolset.Dtf.Compression.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $toolsDir 'WixToolset.Dtf.Compression.Cab.dll'))

$package = Join-Path $projectDir "bin/$Configuration/net48/Vestigo.Installer.Actions.CA.dll"
$archive = New-Object WixToolset.Dtf.Compression.Cab.CabInfo($package)
$files = @($archive.GetFiles() | ForEach-Object Name)
$response = Join-Path $projectDir "obj/$Configuration/net48/Vestigo.Installer.Actions.CA.rsp"
$payloadSources = @(Get-Content -LiteralPath $response | ForEach-Object { $_.Trim('"') })
$payloadSources += Join-Path $projectDir "bin/$Configuration/net48/Vestigo.Installer.Actions.dll"

# Use a fresh folder so an earlier build's dependencies cannot hide missing CAB entries.
$extracted = Join-Path $projectDir ("obj/$Configuration/net48/package-smoke-" + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($extracted)
$resolver = [ResolveEventHandler] {
    param($sender, $eventArgs)
    $name = (New-Object Reflection.AssemblyName($eventArgs.Name)).Name
    $path = Join-Path $extracted ($name + '.dll')
    if (Test-Path -LiteralPath $path) {
        # Byte loads avoid locking the extracted files; no bin/ or NuGet fallback is registered.
        return [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($path))
    }
    return $null
}

try {
    $archive.Unpack($extracted)
    foreach ($source in $payloadSources) {
        $name = [IO.Path]::GetFileName($source)
        if ($files -notcontains $name) { throw "Missing CAB payload: $name" }
        $packed = Join-Path $extracted $name
        if ((Get-FileHash -LiteralPath $source).Hash -ne (Get-FileHash -LiteralPath $packed).Hash) {
            throw "Stale CAB payload: $name"
        }
    }
    if ($files -notcontains 'System.Text.Json.dll') { throw 'System.Text.Json was not packaged.' }
    if ($files -notcontains 'CustomAction.config') { throw 'The CLR host configuration was not packaged.' }

    [AppDomain]::CurrentDomain.add_AssemblyResolve($resolver)
    $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $extracted 'Vestigo.Installer.Actions.dll')))
    $framework = $assembly.GetCustomAttributesData() | Where-Object {
        $_.AttributeType.FullName -eq 'System.Runtime.Versioning.TargetFrameworkAttribute'
    }
    if ($framework.ConstructorArguments[0].Value -ne '.NETFramework,Version=v4.8') {
        throw 'The packaged custom-action assembly does not target net48.'
    }

    # Run the actual extracted implementation, not the source linked into the net10 tests.
    $existing = [char]0xFEFF + @'
/* settings */ {"Keep": [1e3, -0, 1.2300, 123456789012345678901234567890],
 "Vestigo": {"ListenAddress":"127.0.0.1", "ListenPort":6000, "ApiTokens":["existing-test-token"],
 "volumeroots":2, "volumerootaccess":7,
 "modules":{"devices":{"enabled":false,"Keep":1.5E+03}},
 "Duplicate":{"A":1,"B":2,"A":3},},}
'@
    $settings = [Vestigo.Installer.Actions.Logic.ListenSettings]::ReadExisting($existing)
    if ($settings.Port -ne 6000 -or $settings.Tokens[0] -ne 'existing-test-token') { throw 'Listen settings could not be read.' }
    $roots = [Vestigo.Installer.Actions.Logic.RootSettings]::ReadExisting($existing)
    if ($roots.VolumeRoots -ne 'FixedVolumes' -or $roots.VolumeRootAccess -ne 'Read, Write, Execute') { throw 'Numeric root settings changed.' }
    $modules = [Vestigo.Installer.Actions.Logic.ModuleSelection]::ReadExisting($existing)
    if ($modules['Devices'] -ne $false) { throw 'Module settings could not be read.' }
    $modules['Devices'] = $true
    $resolved = [Vestigo.Installer.Actions.Logic.ListenSettings]::Resolve('localhost', 'token', '6001', 'existing-test-token', $settings, $false, $false)
    $resolvedRoots = [Vestigo.Installer.Actions.Logic.RootSettings]::Resolve('fixed', 'rwx', $roots, $true, $true)
    $merged = [Vestigo.Installer.Actions.Logic.ListenSettings]::Merge($existing, $resolved, $modules, $resolvedRoots)
    foreach ($expected in @('1e3', '-0', '1.2300', '123456789012345678901234567890', '1.5E+03', '"volumeroots"', '"devices"', '"enabled": true')) {
        if (-not $merged.Contains($expected)) { throw "Merge changed expected content: $expected" }
    }
    if ($merged.Contains("`r") -or $merged[0] -eq [char]0xFEFF -or -not $merged.EndsWith("`n")) { throw 'Output encoding or line endings changed.' }
    if ([Vestigo.Installer.Actions.Logic.ListenSettings]::ReadExisting($merged).Port -ne 6001) { throw 'Merged settings could not be read.' }
    if ($null -ne [Vestigo.Installer.Actions.Logic.ListenSettings]::ReadExisting('{"Vestigo":{"ListenPort":01}}')) { throw 'Malformed JSON was accepted.' }

    $handoffLog = New-Object 'System.Collections.Generic.List[string]'
    $writeLog = [Action[string]]{ param($m) $handoffLog.Add($m) }
    $props = New-Object Vestigo.Installer.Actions.Logic.DictionaryInstallerProperties
    [Vestigo.Installer.Actions.Logic.SettingsHandoff]::Load($props, $null, $true, $true, $false, $writeLog)
    if ($props.Get('VESTIGO_LISTEN_MODE') -ne '' -or $props.Get('VESTIGO_PORT') -ne '') { throw 'Protected upgrade published fallback listen settings.' }
    $prepared = [Vestigo.Installer.Actions.Logic.SettingsHandoff]::Prepare($props, $true, $false, '')
    $keptJson = '{"Vestigo":{"ListenAddress":"192.168.1.5","ListenPort":6000,"ApiTokens":["existing-test-token"]}}'
    $keptExisting = [Vestigo.Installer.Actions.Logic.ListenSettings]::ReadExisting($keptJson)
    $keptResolved = [Vestigo.Installer.Actions.Logic.SettingsHandoff]::ResolveWrite($prepared, $keptExisting)
    $keptMerged = [Vestigo.Installer.Actions.Logic.ListenSettings]::Merge($keptJson, $keptResolved)
    $keptRead = [Vestigo.Installer.Actions.Logic.ListenSettings]::ReadExisting($keptMerged)
    if ($keptRead.Address -ne '192.168.1.5' -or $keptRead.Port -ne 6000) { throw 'Protected upgrade did not keep the saved listen address and port.' }

    $tunnelSecret = 'net48_fixture_agent_secret_0123456789'
    $pairingJson = '{"relayUrl":"https://relay.example.test","nodeId":"offsite-pc","agentSecret":"' + $tunnelSecret + '","mode":"e2ee"}'
    $pairingCode = 'vestigo-tunnel://v1#' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($pairingJson)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
    $tunnelProps = New-Object Vestigo.Installer.Actions.Logic.DictionaryInstallerProperties
    $tunnelProps.Set('VESTIGO_LISTEN_MODE', 'localhost')
    $tunnelProps.Set('VESTIGO_AUTH_MODE', 'token')
    $tunnelProps.Set('VESTIGO_TUNNEL_PAIRING_CODE', $pairingCode)
    [Vestigo.Installer.Actions.Logic.SettingsHandoff]::Load($tunnelProps, $null, $false, $false, $false, $writeLog)
    $tunnelData = [Vestigo.Installer.Actions.Logic.SettingsHandoff]::Prepare($tunnelProps, $false, $false, '')
    $tunnelListen = [Vestigo.Installer.Actions.Logic.SettingsHandoff]::ResolveWrite($tunnelData, $null)
    $tunnelPatch = [Vestigo.Installer.Actions.Logic.SettingsHandoff]::ResolveTunnelWrite($tunnelData, $null, $tunnelListen, $null)
    $tunnelMerged = [Vestigo.Installer.Actions.Logic.ListenSettings]::Merge($null, $tunnelListen, $null, $null, $null, $tunnelPatch)
    $tunnelSaved = $tunnelMerged | ConvertFrom-Json
    if ($tunnelSaved.Vestigo.ListenAddress -ne '127.0.0.1' -or -not $tunnelSaved.Vestigo.ApiTokens[0] -or
        $tunnelSaved.Vestigo.Tunnel.Mode -ne 'EndToEndTls' -or $tunnelSaved.Vestigo.Tunnel.AgentSecret -ne $tunnelSecret) {
        throw 'Packaged installer did not save authenticated loopback tunnel settings from the pairing code.'
    }

    # Evaluate real Windows ACL descriptors through the packaged policy without requiring elevation
    # or changing ACLs on the CI runner. 0x2 is CreateFiles and 0x40 is DeleteSubdirectoriesAndFiles.
    $actions = $assembly.GetType('Vestigo.Installer.Actions.CustomActions', $true)
    if ($null -eq $actions.GetMethod('VestigoBrowseFile') -or $null -eq $actions.GetMethod('VestigoCaptureTunnelFiles')) {
        throw 'Missing packaged tunnel picker or capture action.'
    }
    $capture = $actions.GetMethod('CaptureTunnelProfile', [Reflection.BindingFlags]'Static, NonPublic')
    $readProtected = $actions.GetMethod('ReadProtectedProfile', [Reflection.BindingFlags]'Static, NonPublic')
    $trustFile = $actions.GetMethod('IsTrustedTunnelFile', [Reflection.BindingFlags]'Static, NonPublic')
    if ($null -eq $capture -or $null -eq $readProtected -or $null -eq $trustFile) {
        throw 'Missing packaged tunnel profile readers.'
    }
    $profileToken = 'net48-fixture-api-token'
    function Assert-Refused([Reflection.MethodInfo]$Method, [string]$Path, [type]$Expected, [string]$Label) {
        $refused = $false
        try { [void]$Method.Invoke($null, [object[]]@($Path)) }
        catch {
            $cause = $_.Exception
            while ($cause -and -not $Expected.IsInstanceOfType($cause)) { $cause = $cause.InnerException }
            if (-not $cause) { throw }
            if ($cause.Message.Contains($tunnelSecret) -or $cause.Message.Contains($profileToken)) {
                throw "Refusal for $Label exposed credential material."
            }
            $refused = $true
        }
        if (-not $refused) { throw "Tunnel profile check accepted $Label." }
    }

    $caPath = Join-Path $extracted 'relay-ca.cer'
    $key = [Security.Cryptography.RSACng]::new(2048)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
            'CN=Vestigo installer test', $key, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1), [DateTimeOffset]::UtcNow.AddDays(1))
        try { $der = $certificate.RawData } finally { $certificate.Dispose() }
    } finally { $key.Dispose() }
    $expectedCa = [Convert]::ToBase64String($der)
    $pem = "-----BEGIN CERTIFICATE-----`r`n" +
        [Convert]::ToBase64String($der, [Base64FormattingOptions]::InsertLineBreaks) + "`r`n-----END CERTIFICATE-----`r`n"
    $profileCore = '{"schema":"vestigo-tunnel-profile","version":1,"mode":"EndToEndTls",' +
        '"relayUrl":"https://relay.example.test","nodeId":"offsite-pc","agentSecret":"' + $tunnelSecret + '"'
    $profileJson = $profileCore + ',"relayCaCertPem":"' + $pem.Replace("`r`n", '\r\n') + '","apiToken":"' + $profileToken +
        '","listenPort":6042,"transport":{"heartbeatInterval":"00:00:30","maxConcurrentStreams":8}}'
    [string]$profilePath = Join-Path $extracted 'tunnel profile.json'
    [IO.File]::WriteAllText($profilePath, $profileJson, (New-Object Text.UTF8Encoding($true)))
    $beforeAcl = (Get-Acl -LiteralPath $profilePath).Sddl
    $captured = $capture.Invoke($null, [object[]]@($profilePath))
    if ($captured.AgentSecret -ne $tunnelSecret -or $captured.ApiToken -ne $profileToken -or $captured.ListenPort -ne 6042 -or
        [Convert]::ToBase64String($captured.DecodeRelayCaDer()) -ne $expectedCa) {
        throw 'Wizard could not capture a tunnel profile with an embedded PEM certificate.'
    }
    if ((Get-Acl -LiteralPath $profilePath).Sddl -ne $beforeAcl) { throw 'Wizard capture changed the profile ACL.' }
    if ($captured.ToString().Contains($tunnelSecret) -or $captured.ToString().Contains($profileToken)) {
        throw 'Tunnel profile text exposed credential material.'
    }

    $handoff = [Vestigo.Installer.Actions.Logic.SettingsHandoff]
    $wizardProps = New-Object Vestigo.Installer.Actions.Logic.DictionaryInstallerProperties
    $handoff::Load($wizardProps, $null, $false, $false, $false, $writeLog)
    $wizardProps.Set('VESTIGO_TUNNEL_UI_APPLIED', '1')
    $wizardProps.Set('VESTIGO_TUNNEL_UI_MODE', 'profile')
    $wizardProps.Set('VESTIGO_TUNNEL_PROFILE', $profilePath)
    $wizardProps.Set('VESTIGO_VALIDATE_TUNNEL', 'details')
    $handoff::StoreProfileSnapshot($wizardProps, $captured)
    $handoff::Apply($wizardProps, $null, $false, $false, $false)
    if ($wizardProps.Get('VESTIGO_INPUT_ERROR') -ne '' -or $wizardProps.Get('VESTIGO_TUNNEL_PROFILE_HAS_TOKEN') -ne '1') {
        throw "Packaged wizard rejected a valid tunnel profile: $($wizardProps.Get('VESTIGO_INPUT_ERROR'))"
    }
    $wizardData = $handoff::Prepare($wizardProps, $false, $false, '')
    # The elevated write must use the captured snapshot, so no file reader is needed.
    $wizardProfile = $handoff::ReadProfileWrite($wizardData, $null)
    $wizardListen = $handoff::ResolveProfileWrite($wizardData, $null, $wizardProfile)
    $profileMerged = [Vestigo.Installer.Actions.Logic.ListenSettings]::Merge($null, $wizardListen, $null, $null, $null,
        $wizardProfile.ToSettingsPatch($caPath)) | ConvertFrom-Json
    if ($profileMerged.Vestigo.ListenAddress -ne '127.0.0.1' -or $profileMerged.Vestigo.ListenPort -ne 6042 -or
        $profileMerged.Vestigo.ApiTokens[0] -ne $profileToken -or $profileMerged.Vestigo.Tunnel.Mode -ne 'EndToEndTls' -or
        $profileMerged.Vestigo.Tunnel.AgentSecret -ne $tunnelSecret -or $profileMerged.Vestigo.Tunnel.RelayCaCertPath -ne $caPath -or
        $profileMerged.Vestigo.Tunnel.MaxConcurrentStreams -ne 8) {
        throw 'Packaged installer did not save authenticated loopback settings from the tunnel profile.'
    }

    Assert-Refused $capture 'tunnel profile.json' ([IO.IOException]) 'a relative path'
    Assert-Refused $capture '\\localhost\share\profile.json' ([IO.IOException]) 'a UNC path'
    [string]$invalidPath = Join-Path $extracted 'invalid profile.json'
    $invalidProfiles = @(
        @{ Label = 'malformed JSON'; Text = '{"schema":' }
        @{ Label = 'an unknown field'; Text = $profileCore + ',"listenAddress":"0.0.0.0"}' }
        @{ Label = 'a plain HTTP relay'; Text = $profileCore.Replace('https://', 'http://') + ',"apiToken":"' + $profileToken + '"}' }
        @{ Label = 'an API token with a space'; Text = $profileCore + ',"apiToken":"' + $profileToken + ' x"}' }
        @{ Label = 'a short API token'; Text = $profileCore + ',"apiToken":"short"}' }
        @{ Label = 'text in place of a certificate'; Text = $profileCore + ',"relayCaCertPem":"Not a certificate"}' }
        @{ Label = 'a malformed certificate'; Text = $profileCore + ',"relayCaCertPem":"-----BEGIN CERTIFICATE-----\nMAQwAgAA\n-----END CERTIFICATE-----"}' }
    )
    foreach ($case in $invalidProfiles) {
        [IO.File]::WriteAllText($invalidPath, $case.Text, (New-Object Text.UTF8Encoding($false)))
        Assert-Refused $capture $invalidPath ([ArgumentException]) $case.Label
    }
    [IO.File]::WriteAllBytes($invalidPath, (New-Object byte[] (1280 * 1024 + 1)))
    Assert-Refused $capture $invalidPath ([IO.IOException]) 'an oversized file'

    # Silent installs read the file elevated, so an ordinary readable file must be refused.
    $openAcl = Get-Acl -LiteralPath $profilePath
    $openAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
        (New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')), 'Read', 'Allow')))
    [IO.File]::SetAccessControl($profilePath, $openAcl)
    Assert-Refused $readProtected $profilePath ([ArgumentException]) 'an unprotected silent profile'
    Assert-Refused $readProtected '\\localhost\share\profile.json' ([ArgumentException]) 'a UNC silent profile'
    $fileAclCases = @(
        @{ Label = 'administrators and SYSTEM only'; Sddl = 'O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)'; Trusted = $true }
        @{ Label = 'untrusted owner'; Sddl = 'O:BUD:P(A;;FA;;;SY)(A;;FA;;;BA)'; Trusted = $false }
        @{ Label = 'untrusted reader'; Sddl = 'O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;BU)'; Trusted = $false }
    )
    foreach ($case in $fileAclCases) {
        $security = New-Object System.Security.AccessControl.FileSecurity
        $security.SetSecurityDescriptorSddlForm($case.Sddl)
        if ($trustFile.Invoke($null, @($security.PSObject.BaseObject)) -ne $case.Trusted) {
            throw "Unexpected packaged profile file trust decision: $($case.Label)"
        }
    }

    $trustDirectory = $actions.GetMethod('IsTrustedPairingDirectory', [Reflection.BindingFlags]'Static, NonPublic')
    $directoryAclCases = @(
        @{ Label = 'trusted owner, untrusted readers'; Sddl = 'O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;BU)'; Parent = $true; Trusted = $true }
        @{ Label = 'untrusted owner'; Sddl = 'O:BUD:P(A;;FA;;;SY)(A;;FA;;;BA)'; Parent = $false; Trusted = $false }
        @{ Label = 'untrusted immediate writer'; Sddl = 'O:BAD:P(A;;FA;;;BA)(A;;0x2;;;BU)'; Parent = $true; Trusted = $false }
        @{ Label = 'unrelated creates in higher ancestor'; Sddl = 'O:BAD:P(A;;FA;;;BA)(A;;0x2;;;BU)'; Parent = $false; Trusted = $true }
        @{ Label = 'untrusted child deletion in higher ancestor'; Sddl = 'O:BAD:P(A;;FA;;;BA)(A;;0x40;;;BU)'; Parent = $false; Trusted = $false }
        @{ Label = 'inherit-only child rights'; Sddl = 'O:BAD:P(A;;FA;;;BA)(A;OIIO;0x2;;;BU)'; Parent = $true; Trusted = $true }
    )
    foreach ($case in $directoryAclCases) {
        $security = New-Object System.Security.AccessControl.DirectorySecurity
        $security.SetSecurityDescriptorSddlForm($case.Sddl)
        # Windows PowerShell wraps New-Object output in PSObject; CLR reflection requires the underlying instance.
        if ($trustDirectory.Invoke($null, @($security.PSObject.BaseObject, [bool]$case.Parent)) -ne $case.Trusted) {
            throw "Unexpected packaged pairing directory trust decision: $($case.Label)"
        }
    }

    $repairProps = New-Object Vestigo.Installer.Actions.Logic.DictionaryInstallerProperties
    [Vestigo.Installer.Actions.Logic.SettingsHandoff]::Load($repairProps, $null, $true, $false, $true, $writeLog)
    $repairData = [Vestigo.Installer.Actions.Logic.SettingsHandoff]::Prepare($repairProps, $false, $true, '')
    $repairListen = [Vestigo.Installer.Actions.Logic.SettingsHandoff]::ResolveWrite($repairData, [Vestigo.Installer.Actions.Logic.ListenSettings]::ReadExisting($tunnelMerged))
    $existingTunnel = [Vestigo.Installer.Actions.Logic.TunnelSettings]::ReadExisting($tunnelMerged)
    $repairPatch = [Vestigo.Installer.Actions.Logic.SettingsHandoff]::ResolveTunnelWrite($repairData, $existingTunnel, $repairListen, $null)
    $repairMerged = [Vestigo.Installer.Actions.Logic.ListenSettings]::Merge($tunnelMerged, $repairListen, $null, $null, $null, $repairPatch)
    if ([Vestigo.Installer.Actions.Logic.TunnelSettings]::ReadExisting($repairMerged).ToJsonString() -ne $existingTunnel.ToJsonString()) {
        throw 'Packaged installer repair changed the saved tunnel settings.'
    }

    $ruleSync = [Vestigo.Installer.Actions.Logic.FirewallRuleSync]
    $ruleName = $ruleSync::RuleName
    $firewall = New-Object Vestigo.Installer.Actions.Logic.MemoryFirewallRuleStore
    [void]$firewall.Add($ruleSync::CreateRule(5098, $ruleName))
    [void]$firewall.Add($ruleSync::CreateRule(1, $ruleName))
    $ruleSync::Sync($keptResolved, $firewall, $writeLog, $ruleName)
    if ($firewall.Rules.Count -ne 1 -or $firewall.Rules[0].LocalPorts -ne '6000') { throw 'Firewall sync did not leave one rule on the saved port.' }
    # The packaged net48 store must populate and read back real HNetCfg.FWRule objects. An in-memory store never
    # hit the COM rules (empty RemotePorts is rejected with E_INVALIDARG), which let a broken firewall rule ship.
    $storeType = [Vestigo.Installer.Actions.Logic.WindowsFirewallRuleStore]
    $comRuleType = [Type]::GetTypeFromProgID('HNetCfg.FWRule')
    if ($null -eq $comRuleType) { throw 'HNetCfg.FWRule is not registered.' }
    $comCases = @(
        @{ Label = 'unrestricted'; Record = $ruleSync::CreateRule(5098, 'Vestigo-smoke-fw') },
        @{ Label = 'protocol any'; Record = (New-Object Vestigo.Installer.Actions.Logic.FirewallRuleRecord(
            'Vestigo-smoke-fw', 'smoke', 256, '*', '*', 1, 1, 0x7FFFFFFF, $false, 'All', '*', '', '', '*', $false)) }
    )
    foreach ($case in $comCases) {
        $comRule = [Activator]::CreateInstance($comRuleType)
        try {
            $storeType::PopulateComRule($comRule, $case.Record)
            $readBack = $storeType::ReadComRule($comRule)
            if ($readBack.Protocol -ne $case.Record.Protocol -or $readBack.Enabled -ne $case.Record.Enabled) {
                throw "Real firewall rule round trip changed the $($case.Label) rule."
            }
            if ($case.Label -eq 'unrestricted' -and -not $ruleSync::SameRule($readBack, $case.Record)) {
                throw 'The unrestricted rule read back from Windows Firewall does not match the requested one.'
            }
        }
        finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($comRule) }
    }

    foreach ($line in $handoffLog) {
        if ($line.Contains('existing-test-token') -or $line.Contains($tunnelSecret) -or $line.Contains($pairingCode) -or $line.Contains($profileToken)) {
            throw 'Installer log contains credential material.'
        }
    }

    foreach ($invalid in @('{"\uDC00":1}', '{"\uD800":1}', '{"x":"\uDC00"}', '{"x":"\uD800"}', '{"x":["\uD800"]}')) {
        $rejected = $false
        try { [void][Vestigo.Installer.Actions.Logic.SettingsJson]::Parse($invalid) }
        catch {
            $cause = $_.Exception
            while ($null -ne $cause.InnerException -and $cause -isnot [FormatException]) { $cause = $cause.InnerException }
            if ($cause -isnot [FormatException]) { throw }
            $rejected = $true
        }
        if (-not $rejected) { throw 'Invalid Unicode was accepted by the packaged parser.' }
        if ($null -ne [Vestigo.Installer.Actions.Logic.ListenSettings]::ReadExisting($invalid)) { throw 'Invalid Unicode was accepted by listen settings.' }
        if ($null -ne [Vestigo.Installer.Actions.Logic.RootSettings]::ReadExisting($invalid)) { throw 'Invalid Unicode was accepted by root settings.' }
        if ([Vestigo.Installer.Actions.Logic.ModuleSelection]::ReadExisting($invalid).Count -ne 0) { throw 'Invalid Unicode was accepted by module settings.' }
    }

    # The packaged spool\helper provisioning must classify scratch names and refuse links and foreign content.
    $provisioning = [Vestigo.Installer.Actions.Logic.HelperDirectoryProvisioning]
    if (-not $provisioning::IsDisposableScratchName('0123456789abcdef0123456789abcdef.json')) { throw 'Helper scratch name was rejected.' }
    if ($provisioning::IsDisposableScratchName('report.txt')) { throw 'A foreign helper file was treated as scratch.' }
    $helperRoot = Join-Path $extracted ('helper-smoke-' + [Guid]::NewGuid().ToString('N'))
    $helperSpool = Join-Path $helperRoot 'spool'
    $helperDir = Join-Path $helperSpool 'helper'
    [void][IO.Directory]::CreateDirectory($helperDir)
    try {
        [IO.File]::WriteAllText((Join-Path $helperDir 'keep.txt'), 'x')
        $helperLog = New-Object 'System.Collections.Generic.List[string]'
        $store = New-Object Vestigo.Installer.Actions.Logic.WindowsHelperDirectoryStore ([Action[string]]{ param($m) $helperLog.Add($m) })
        $refused = $false
        try { [void]$provisioning::Prepare($helperSpool, $store) }
        catch {
            $cause = $_.Exception
            while ($null -ne $cause.InnerException -and $cause -isnot [InvalidOperationException]) { $cause = $cause.InnerException }
            if ($cause -isnot [InvalidOperationException] -or -not $cause.Message.Contains($helperDir) -or -not $cause.Message.Contains('keep.txt')) { throw }
            $refused = $true
        }
        if (-not $refused) { throw 'A helper directory with foreign content was not refused by the packaged assembly.' }
        if (-not (Test-Path -LiteralPath (Join-Path $helperDir 'keep.txt'))) { throw 'Refusal deleted helper content.' }
    }
    finally {
        $helperCleanup = [IO.Path]::GetFullPath($helperRoot)
        if ($helperCleanup.StartsWith([IO.Path]::GetFullPath($extracted), [StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item -LiteralPath $helperCleanup -Recurse -Force
        }
    }

    Write-Host "Verified net48 custom-action CAB: $($files.Count) entries; extracted settings read/merge/write passed on CLR $([Environment]::Version)."
}
finally {
    [AppDomain]::CurrentDomain.remove_AssemblyResolve($resolver)
    # Check the resolved deletion target remains inside this project's intermediate output.
    $intermediateRoot = [IO.Path]::GetFullPath((Join-Path $projectDir "obj/$Configuration/net48")) + [IO.Path]::DirectorySeparatorChar
    $cleanupPath = [IO.Path]::GetFullPath($extracted)
    if (-not $cleanupPath.StartsWith($intermediateRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to clean a path outside the custom-action intermediate directory.'
    }
    Remove-Item -LiteralPath $cleanupPath -Recurse -Force
}
