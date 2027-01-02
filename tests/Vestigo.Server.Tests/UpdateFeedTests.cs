using System.Text;
using System.Text.Json;

using Minisign;

using Vestigo.Build;

namespace Vestigo.Server.Tests;

public class UpdateFeedTests
{
    [Fact]
    public void Manifest_DescribesOnlyTheSignedBuildbotPackage()
    {
        byte[] bytes = UpdateFeed.CreateManifest(Sample());
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.DoesNotContain((byte)0, bytes);

        using JsonDocument document = JsonDocument.Parse(bytes);
        JsonElement root = document.RootElement;
        JsonElement release = root.GetProperty("releases")[0];
        Assert.Equal(42, root.GetProperty("manifestVersion").GetInt64());
        Assert.Equal("1.2.3.4", release.GetProperty("version").GetString());
        Assert.Equal(UpdateFeed.PackageUrl("1.2.3.4"), release.GetProperty("downloadUrl").GetString());
        Assert.Equal(
            "https://buildbot.nefarius.at/builds/Vestigo/latest/Vestigo-v1.2.3.4.msi",
            release.GetProperty("downloadUrl").GetString());
        Assert.Equal(3_960_832, release.GetProperty("downloadSize").GetInt64());
        Assert.Equal(new string('a', 64), release.GetProperty("checksum").GetProperty("checksum").GetString());
        Assert.Equal("SHA256", release.GetProperty("checksum").GetProperty("checksumAlg").GetString());
        Assert.Equal(UpdateFeed.LaunchArguments, release.GetProperty("launchArguments").GetString());
        Assert.True(release.GetProperty("runAsAdmin").GetBoolean());
        Assert.Equal(UpdateFeed.PublisherSubject, release.GetProperty("signature").GetProperty("subjectName").GetString());
        Assert.Equal("Required", root.GetProperty("shared").GetProperty("signatureVerificationMode").GetString());
        Assert.Equal("Strict", root.GetProperty("shared").GetProperty("signaturePolicy").GetString());
        Assert.Equal("FromConfiguration", root.GetProperty("shared").GetProperty("signatureStrategy").GetString());
        Assert.Equal(
            new[] { 0, 3010, 1641 },
            release.GetProperty("exitCode").GetProperty("successCodes").EnumerateArray().Select(item => item.GetInt32()).ToArray());
        JsonElement cancelled = release.GetProperty("exitCode").GetProperty("messages").GetProperty("1602");
        Assert.False(cancelled.TryGetProperty("isSuccess", out JsonElement success) && success.GetBoolean());
        Assert.Equal("2026-10-12T00:00:00Z", release.GetProperty("publishedAt").GetString());
        string summary = release.GetProperty("summary").GetString();
        Assert.Equal(
            UpdateFeed.DefaultSummary("1.2.3.4", "https://github.com/nefarius/Vestigo/releases/tag/v1.2.3"),
            summary);
        Assert.Contains("[Release notes](https://github.com/nefarius/Vestigo/releases/tag/v1.2.3)", summary, StringComparison.Ordinal);
        UpdateFeed.RequireBuildbotResources(root);
        string json = Encoding.UTF8.GetString(bytes);
        Assert.Equal(1, CountOf(json, "github.com"));
        Assert.Contains("https://github.com/nefarius/Vestigo/releases/tag/v1.2.3", json, StringComparison.Ordinal);
        Assert.DoesNotContain("github.com/nefarius/Vestigo/releases/download", json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("v1.2.3", false)]
    [InlineData("v1.2.3.4", false)]
    [InlineData("v1.2.3+build.1", false)]
    [InlineData("v1.2.3-beta.1", true)]
    [InlineData("v1.2.3-alpha.0", true)]
    [InlineData("v1.2.3-rc.2", true)]
    [InlineData("v1.2.3-beta.1+sha.1234", true)]
    [InlineData("v1.2.3.0-preview.1", true)]
    public void ReleaseTag_ClassifiesStableAndPrereleaseTags(string tag, bool prerelease)
    {
        Assert.True(UpdateFeed.TryClassifyReleaseTag(tag, out bool isPrerelease));
        Assert.Equal(prerelease, isPrerelease);
        Assert.Equal(prerelease, UpdateFeed.IsPrereleaseTag(tag));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.2.3")]
    [InlineData("v1.2")]
    [InlineData("v01.2.3")]
    [InlineData("v1.2.3-")]
    [InlineData("v1.2.3-beta..1")]
    [InlineData("vfoo")]
    public void ReleaseTag_RejectsInvalidTags(string tag)
    {
        Assert.False(UpdateFeed.TryClassifyReleaseTag(tag, out bool isPrerelease));
        Assert.False(isPrerelease);
        Assert.False(UpdateFeed.IsPrereleaseTag(tag));
    }

    [Fact]
    public void Manifest_RejectsAPrereleaseTagAndOtherReleaseUrls()
    {
        string[] rejected =
        [
            "https://github.com/nefarius/Vestigo/releases/tag/v1.2.3-beta.1",
            "https://github.com/nefarius/Vestigo/releases/tag/v1.2.3-rc.1",
            "https://github.com/nefarius/Vestigo/releases",
            "https://github.com/nefarius/Vestigo/releases/tag/v1.2.3/extra",
            "https://github.com/other/Vestigo/releases/tag/v1.2.3",
            "http://github.com/nefarius/Vestigo/releases/tag/v1.2.3",
            "https://github.com/nefarius/Vestigo/releases/tag/v1.2.3?asset=1",
            "https://user@github.com/nefarius/Vestigo/releases/tag/v1.2.3",
            "https://github.com.evil/nefarius/Vestigo/releases/tag/v1.2.3",
            "https://github.com/nefarius/Vestigo/releases/download/v1.2.3/Vestigo.msi",
            ""
        ];
        foreach (string releaseUrl in rejected)
        {
            Assert.Throws<ArgumentException>(() => UpdateFeed.CreateManifest(Sample(releaseUrl)));
        }

        using JsonDocument document = JsonDocument.Parse(
            UpdateFeed.CreateManifest(Sample("https://github.com/nefarius/Vestigo/releases/tag/v1.2.3")));
        Assert.Contains(
            "[Release notes](https://github.com/nefarius/Vestigo/releases/tag/v1.2.3)",
            document.RootElement.GetProperty("releases")[0].GetProperty("summary").GetString(),
            StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() => UpdateFeed.CreateManifest(Sample(
            "https://github.com/nefarius/Vestigo/releases/tag/v1.2.3",
            "Signed release. Also see https://evil.example/update.msi")));
        using JsonDocument packageUrl = JsonDocument.Parse(
            """{"downloadUrl":"https://github.com/nefarius/Vestigo/releases/tag/v1.2.3"}""");
        Assert.Throws<InvalidOperationException>(() => UpdateFeed.RequireBuildbotResources(packageUrl.RootElement));
    }

    [Fact]
    public void Manifest_NormalizesTheChecksumAndRejectsAnEmptyFeed()
    {
        const string digest = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
        UpdateManifestSpec spec = new()
        {
            ProductVersion = "1.2.3.4",
            ManifestVersion = 42,
            PublishedAt = DateTimeOffset.Parse("2026-10-12T00:00:00Z"),
            DownloadSize = 3_960_832,
            Sha256 = digest.ToUpperInvariant(),
            ReleaseUrl = "https://github.com/nefarius/Vestigo/releases/tag/v1.2.3"
        };
        using JsonDocument document = JsonDocument.Parse(UpdateFeed.CreateManifest(spec));
        Assert.Equal(digest, document.RootElement.GetProperty("releases")[0].GetProperty("checksum").GetProperty("checksum").GetString());
        Assert.Throws<ArgumentOutOfRangeException>(() => UpdateFeed.CreateManifest(new UpdateManifestSpec
        {
            ProductVersion = "1.2.3.4",
            ManifestVersion = 0,
            PublishedAt = spec.PublishedAt,
            DownloadSize = spec.DownloadSize,
            Sha256 = spec.Sha256
        }));
    }

    [Fact]
    public void Manifest_RoundTripsMinisignAndRejectsAnotherKey()
    {
        string directory = Directory.CreateTempSubdirectory("vestigo-manifest").FullName;
        try
        {
            Core.GenerateKeyPair("test-password", true, directory, "vestigo-test");
            string manifestPath = Path.Combine(directory, UpdateFeed.ManifestFileName);
            File.WriteAllBytes(manifestPath, UpdateFeed.CreateManifest(Sample()));
            UpdateFeed.SignManifest(manifestPath, Path.Combine(directory, "vestigo-test.key"), "test-password");
            string publicKey = File.ReadAllLines(Path.Combine(directory, "vestigo-test.pub"))[1].Trim();
            UpdateFeed.VerifyManifest(manifestPath, publicKey);
            Assert.Throws<InvalidOperationException>(() => UpdateFeed.VerifyManifest(manifestPath, UpdateFeed.ManifestPublicKey));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void UpdaterPackage_UsesThePinnedReleaseAndBuildbotFeed()
    {
        string root = FindRepositoryRoot();
        using JsonDocument configuration = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(root, "installer", UpdateFeed.UpdaterConfiguration)));
        JsonElement instance = configuration.RootElement.GetProperty("instance");
        JsonElement shared = configuration.RootElement.GetProperty("shared");
        Assert.Equal("Local", instance.GetProperty("authority").GetString());
        Assert.Equal("vestigo", instance.GetProperty("stateId").GetString());
        Assert.Equal(UpdateFeed.ManifestUrl, instance.GetProperty("serverUrlTemplate").GetString());
        Assert.Equal("RegistryValue", shared.GetProperty("detectionMethod").GetString());
        Assert.Equal(UpdateFeed.RegistryKey, shared.GetProperty("detection").GetProperty("key").GetString());
        Assert.Equal(UpdateFeed.RegistryValue, shared.GetProperty("detection").GetProperty("value").GetString());
        Assert.Equal("HKLM", shared.GetProperty("detection").GetProperty("hive").GetString());
        Assert.Equal("WOW64_64KEY", shared.GetProperty("detection").GetProperty("view").GetString());
        Assert.True(shared.GetProperty("runAsTemporaryCopy").GetBoolean());
        Assert.True(shared.GetProperty("allowUserToDisableUpdates").GetBoolean());
        Assert.Equal("Required", shared.GetProperty("signatureVerificationMode").GetString());
        Assert.Equal("Strict", shared.GetProperty("signaturePolicy").GetString());
        Assert.Equal("FromConfiguration", shared.GetProperty("signatureStrategy").GetString());
        Assert.Equal(UpdateFeed.PublisherSubject, shared.GetProperty("signatureConfig").GetProperty("subjectName").GetString());
        UpdateFeed.RequireBuildbotResources(configuration.RootElement);

        string installer = File.ReadAllText(Path.Combine(root, "installer", "Program.cs")).Replace("\r\n", "\n");
        Assert.Contains("using WixSharp.CommonTasks;", installer, StringComparison.Ordinal);
        Assert.Contains("internal const string UpdaterFeature = \"Updater\"", installer, StringComparison.Ordinal);
        Assert.Contains("feature.Add(updaterFeature)", installer, StringComparison.Ordinal);
        Assert.Contains("new WixSharp.File(updaterFeature, options.UpdaterExe)", installer, StringComparison.Ordinal);
        Assert.Contains("new WixSharp.File(updaterFeature, updaterConfigurationPath)", installer, StringComparison.Ordinal);
        Assert.Contains("new WixSharp.File(feature, options.CredentialProviderDll)", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("new WixSharp.File(interactiveLogon,", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("moduleFeatures[ModuleSelection.SystemInteractiveLogon]", installer, StringComparison.Ordinal);
        Assert.Contains("new RegKey(\n                    updaterFeature,", installer, StringComparison.Ordinal);
        Assert.Contains("UpdaterRegistry.Read", installer, StringComparison.Ordinal);
        Assert.Contains("version.ToString()", installer, StringComparison.Ordinal);
        Assert.Contains("Win64 = true", installer, StringComparison.Ordinal);
        Assert.Contains(UpdateFeed.UpdaterExecutable, installer, StringComparison.Ordinal);
        Assert.Contains("--install --silent --override-success-code 0", installer, StringComparison.Ordinal);
        Assert.Contains("--uninstall --silent --override-success-code 0", installer, StringComparison.Ordinal);
        Assert.Contains(
            "NOT (REMOVE~=\\\"ALL\\\") AND &Updater=3 AND UserSID<>\\\"S-1-5-18\\\"",
            installer,
            StringComparison.Ordinal);
        Assert.Equal(UpdateFeed.ManifestPublicKey, Vestigo.Updates.UpdateEndpoints.ManifestPublicKey);
        Assert.Equal(UpdateFeed.DirectoryUrl, Vestigo.Updates.UpdateEndpoints.DirectoryUrl);
        Assert.Equal(UpdateFeed.ReleaseNotesUrlPrefix, Vestigo.Updates.UpdateEndpoints.ReleaseNotesUrlPrefix);
        Assert.Equal(UpdateFeed.RegistryKey, Vestigo.Updates.UpdateEndpoints.RegistryKey);
        Assert.Equal(UpdateFeed.UpdaterExecutable, Vestigo.Updates.UpdateEndpoints.UpdaterExecutable);
        Assert.Contains("!Updater=3 AND &Updater=2", installer, StringComparison.Ordinal);
        Assert.Contains("WIX_UPGRADE_DETECTED AND &Updater=2", installer, StringComparison.Ordinal);
        Assert.Contains("DeregisterLegacyVestigoUpdater", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("NOT REMOVE AND &Updater=3", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("NOT UPGRADINGPRODUCTCODE", installer, StringComparison.Ordinal);
        Assert.Contains("Return.ignore", installer, StringComparison.Ordinal);
        Assert.Contains("Impersonate = true", installer, StringComparison.Ordinal);
        Assert.Contains("Step.InstallFinalize", installer, StringComparison.Ordinal);
        Assert.Contains("Step.RemoveFiles", installer, StringComparison.Ordinal);
        Assert.Contains("Step.RemoveExistingProducts", installer, StringComparison.Ordinal);

        string listenPage = File.ReadAllText(Path.Combine(root, "installer", "ListenPage.cs"));
        Assert.Contains("ListenPage.Generate(document, actionsPackagePath, UpdaterFeature)", installer, StringComparison.Ordinal);
        Assert.Contains("ConfigureFeatures(package, updaterFeature)", listenPage, StringComparison.Ordinal);
        Assert.Contains("\"Automatic updates\"", listenPage, StringComparison.Ordinal);
        Assert.Contains("updater.SetAttributeValue(\"Level\", \"1\")", listenPage, StringComparison.Ordinal);
        Assert.Contains("updater.SetAttributeValue(\"Display\", \"collapse\")", listenPage, StringComparison.Ordinal);
        Assert.Contains("THIRD-PARTY-NOTICES.txt", installer, StringComparison.Ordinal);
        Assert.Contains("OutFileName = \"Vestigo-v\" + version", installer, StringComparison.Ordinal);
        Assert.Contains(UpdateFeed.CurrentPackagePointerFileName, installer, StringComparison.Ordinal);

        string build = File.ReadAllText(Path.Combine(root, "build", "Build.cs"));
        Assert.Contains("DependsOn(PublishLocal, PublishInputHelper, PrepareUpdater, PrepareNefcon, PrepareDebugView, PrepareRipgrep, BuildCredentialProvider)", build, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_INSTALLER_NEFCON", build, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_INSTALLER_NEFCON", installer, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_INSTALLER_DEBUGVIEW", build, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_INSTALLER_DEBUGVIEW", installer, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_INSTALLER_RIPGREP", build, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_INSTALLER_RIPGREP", installer, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_INSTALLER_CREDPROVIDER", build, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_INSTALLER_CREDPROVIDER", installer, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_INSTALLER_INPUTHELPER", build, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_INSTALLER_INPUTHELPER", installer, StringComparison.Ordinal);
        Assert.Contains("Vestigo.InputHelper.exe", installer, StringComparison.Ordinal);
        Assert.Contains("ripgrep-LICENSE.txt", installer, StringComparison.Ordinal);
        Assert.Contains("nefcon-LICENSE.txt", installer, StringComparison.Ordinal);
        Assert.Contains("DebugViewPP-LICENSE.txt", installer, StringComparison.Ordinal);
        Assert.Contains("RequireTrustedPublisher(stagedPath, UpdateFeed.PublisherSubject)", build, StringComparison.Ordinal);
        Assert.Contains("RequireCurrentMsi(InstallerOutputDir)", build, StringComparison.Ordinal);
        Assert.Contains("UpdateFeed.CurrentPackagePointerFileName", build, StringComparison.Ordinal);
        Assert.Contains("UpdateFeed.PackageFileName(productVersion)", build, StringComparison.Ordinal);
        Assert.Equal("Vestigo-v1.2.3.4.msi", UpdateFeed.PackageFileName("1.2.3.4"));
        Assert.Equal("current-msi.txt", UpdateFeed.CurrentPackagePointerFileName);
        Assert.Equal("Vestigo-v*.msi", UpdateFeed.PackageFileNamePattern);
        Assert.Equal("1.20.1", UpdateFeed.UpdaterVersion);
        Assert.Equal("264669ec480264f36bb425dd81d51e6402f61d68d9177522f914aa9fcdfca806", UpdateFeed.UpdaterArchiveSha256);
        Assert.Equal("RWTZDJM+Ify8UukJiWfvLcLvjvrVlHcXY/A9cgbOIStr+c19FIlY8x4B", UpdateFeed.ManifestPublicKey);

        string notices = File.ReadAllText(Path.Combine(root, "installer", "THIRD-PARTY-NOTICES.txt"));
        Assert.Contains("BSD 3-Clause License", notices, StringComparison.Ordinal);
        Assert.Contains("Benjamin Höglinger-Stelzer", notices, StringComparison.Ordinal);
        Assert.Contains("Vicius 1.20.1", notices, StringComparison.Ordinal);
        Assert.Contains("DebugView++ 1.30.0.0", notices, StringComparison.Ordinal);
        Assert.Contains("Boost Software License", notices, StringComparison.Ordinal);
        Assert.Contains($"ripgrep {RipgrepPin.Version}", notices, StringComparison.Ordinal);
        Assert.Contains("log 0.4.", notices, StringComparison.Ordinal);
        Assert.Contains("regex 1.", notices, StringComparison.Ordinal);
        Assert.Contains("encoding_rs 0.8.", notices, StringComparison.Ordinal);
        Assert.Contains("WHATWG", notices, StringComparison.Ordinal);
        Assert.Contains("PCRE2 10.45", notices, StringComparison.Ordinal);
        Assert.Contains("PCRE2 License", notices, StringComparison.Ordinal);

        string workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "build.yml"));
        Assert.Contains("needs: [build, security, osv]", workflow, StringComparison.Ordinal);
        Assert.Contains("gitleaks detect", workflow, StringComparison.Ordinal);
        Assert.Contains("gitleaks dir .", workflow, StringComparison.Ordinal);
        Assert.Contains("semgrep scan --config p/csharp", workflow, StringComparison.Ordinal);
        Assert.Contains("semgrep/semgrep@sha256:2e45517a85e13a9cca14a2a00df6bb48affd66b8ebfae1b0991cd57578362fb0", workflow, StringComparison.Ordinal);
        Assert.Contains("wix extension add -g WixToolset.Util.wixext/5.0.2", workflow, StringComparison.Ordinal);
        Assert.Contains("Vestigo.Installer.Actions/Vestigo.Installer.Actions.csproj", workflow, StringComparison.Ordinal);
        Assert.Contains("input-helper/Vestigo.InputHelper.csproj", workflow, StringComparison.Ordinal);
        Assert.Contains("input-helper/packages.lock.json", workflow, StringComparison.Ordinal);
        Assert.Contains("client/Vestigo.Connect/Vestigo.Connect.csproj", workflow, StringComparison.Ordinal);
        Assert.Contains("client/Vestigo.Connect/packages.lock.json", workflow, StringComparison.Ordinal);
        Assert.Contains("tests/Vestigo.Connect.Tests/packages.lock.json", workflow, StringComparison.Ordinal);
        Assert.Contains("publish-connect:", workflow, StringComparison.Ordinal);
        Assert.Contains("relay/Vestigo.Relay/packages.lock.json", workflow, StringComparison.Ordinal);
        Assert.Contains("publish-relay:", workflow, StringComparison.Ordinal);
        Assert.Contains("needs: [build-installer, publish-connect, publish-connect-macos, publish-relay, tunnel-integration]", workflow,
            StringComparison.Ordinal);
        Assert.Contains("vestigo-connect-win-x64.zip", workflow, StringComparison.Ordinal);
        Assert.Contains("publish-x64/input-helper/Vestigo.InputHelper.exe", workflow, StringComparison.Ordinal);
        Assert.Contains("PublishInputHelper", workflow, StringComparison.Ordinal);
        Assert.Contains("installer/Vestigo.Installer.Actions/packages.lock.json", workflow, StringComparison.Ordinal);
        Assert.Contains("ghcr.io/google/osv-scanner-action@sha256:d54770fe0b09493894e76a02aaed9f51a0513fa57c5186452a755d257b0068a6", workflow, StringComparison.Ordinal);
        int verified = workflow.IndexOf("Verify signed MSI", StringComparison.Ordinal);
        int signed = workflow.IndexOf("Sign update manifest", StringComparison.Ordinal);
        int uploaded = workflow.IndexOf("Upload MSI artifact", StringComparison.Ordinal);
        int webhook = workflow.IndexOf("Send webhook to Buildbot", StringComparison.Ordinal);
        Assert.True(verified >= 0 && verified < signed && signed < uploaded && uploaded < webhook);
        Assert.Contains("updates.json.minisig", workflow, StringComparison.Ordinal);
        Assert.Contains("github.run_id", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "VESTIGO_RELEASE_URL: https://github.com/nefarius/Vestigo/releases/tag/",
            workflow,
            StringComparison.Ordinal);
        Assert.Contains("--release-url \"$env:VESTIGO_RELEASE_URL\"", workflow, StringComparison.Ordinal);
        Assert.Contains("ReleaseUrl = ReleaseUrl", build, StringComparison.Ordinal);
        Assert.Contains("dist/updates.json", workflow, StringComparison.Ordinal);
        Assert.Contains("Vestigo-v*.msi", workflow, StringComparison.Ordinal);
        Assert.Contains("Resolve versioned MSI", workflow, StringComparison.Ordinal);
        Assert.Contains("current-msi.txt", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("installer/Vestigo.msi", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("dist/Vestigo.msi", workflow, StringComparison.Ordinal);

        Assert.Contains("is_stable: ${{ steps.release_tag.outputs.is_stable }}", workflow, StringComparison.Ordinal);
        Assert.Contains("is_prerelease: ${{ steps.release_tag.outputs.is_prerelease }}", workflow, StringComparison.Ordinal);
        Assert.Contains(UpdateFeed.ReleaseTagPatternText, workflow, StringComparison.Ordinal);
        Assert.Contains("RELEASE_TAG: ${{ github.ref_name }}", workflow, StringComparison.Ordinal);
        Assert.Contains("$tag = $env:RELEASE_TAG", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("$tag = '${{ github.ref_name }}'", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "if: success() && startsWith(github.ref, 'refs/tags/v') && steps.release_tag.outputs.is_stable == 'true'",
            workflow,
            StringComparison.Ordinal);
        Assert.Contains(
            "if: startsWith(github.ref, 'refs/tags/v') && needs.build-installer.outputs.is_stable == 'true'",
            workflow,
            StringComparison.Ordinal);
        Assert.Contains("Upload prerelease MSI artifact", workflow, StringComparison.Ordinal);
        int prereleaseUpload = workflow.IndexOf("Upload prerelease MSI artifact", StringComparison.Ordinal);
        int notify = workflow.IndexOf("notify-buildbot:", StringComparison.Ordinal);
        Assert.True(prereleaseUpload >= 0 && notify > prereleaseUpload);
        string prereleaseUploadBlock = workflow[prereleaseUpload..notify];
        Assert.Contains("publish-x64/installer/Vestigo-v*.msi", prereleaseUploadBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("updates.json", prereleaseUploadBlock, StringComparison.Ordinal);
        Assert.Contains("prerelease: false", workflow, StringComparison.Ordinal);
        Assert.Contains("prerelease: true", workflow, StringComparison.Ordinal);
        Assert.Contains("make_latest: false", workflow, StringComparison.Ordinal);
        int relayDownload = workflow.IndexOf("Download vestigo-relay", StringComparison.Ordinal);
        int classification = workflow.IndexOf("Assert release classification", StringComparison.Ordinal);
        int stablePublish = workflow.IndexOf("Publish GitHub Release", StringComparison.Ordinal);
        int preReleasePublish = workflow.IndexOf("Publish GitHub Pre-release", StringComparison.Ordinal);
        Assert.True(relayDownload >= 0 && classification > relayDownload
            && stablePublish > classification && preReleasePublish > stablePublish);
        Assert.Contains("pattern: vestigo-relay-*", workflow[relayDownload..classification], StringComparison.Ordinal);
        string stablePublishBlock = workflow[stablePublish..preReleasePublish];
        string preReleasePublishBlock = workflow[preReleasePublish..];
        foreach (string archive in new[]
        {
            "dist/vestigo-relay-win-x64.zip",
            "dist/vestigo-relay-linux-x64.tar.gz",
            "dist/vestigo-relay-linux-arm64.tar.gz"
        })
        {
            Assert.Contains(archive, stablePublishBlock, StringComparison.Ordinal);
            Assert.Contains(archive, preReleasePublishBlock, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("dist/updates.json", preReleasePublishBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("dist/updates.json.minisig", preReleasePublishBlock, StringComparison.Ordinal);
    }

    private static UpdateManifestSpec Sample(
        string releaseUrl = "https://github.com/nefarius/Vestigo/releases/tag/v1.2.3",
        string? summary = null)
    {
        return new UpdateManifestSpec
        {
            ProductVersion = "1.2.3.4",
            ManifestVersion = 42,
            PublishedAt = DateTimeOffset.Parse("2026-10-12T00:00:00Z"),
            DownloadSize = 3_960_832,
            Sha256 = new string('a', 64),
            Summary = summary,
            ReleaseUrl = releaseUrl
        };
    }

    private static int CountOf(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Vestigo.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }
}
