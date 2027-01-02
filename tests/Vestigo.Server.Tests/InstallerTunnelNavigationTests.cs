using System.Data;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Vestigo.Installer;
using Vestigo.Installer.Actions.Logic;

namespace Vestigo.Server.Tests;

public sealed class InstallerTunnelNavigationTests
{
    private static readonly XElement Ui = ListenPage.BuildUi();
    private static readonly XNamespace Wix = Ui.Name.Namespace;

    private const string Profile = SettingsHandoff.TunnelUiProfile;

    [Theory]
    [InlineData(TunnelSettings.Off, false, false, TlsSettings.ModeOff, false)]
    [InlineData(TunnelSettings.Off, true, false, TlsSettings.ModeCertificate, false)]
    [InlineData(TunnelSettings.Keep, false, true, TlsSettings.UiKeep, true)]
    [InlineData(TunnelSettings.Keep, false, true, TlsSettings.UiCertificate, false)]
    [InlineData(Profile, true, false, TlsSettings.ModeOff, false)]
    [InlineData(Profile, true, true, TlsSettings.UiCertificate, true)]
    [InlineData(Profile, false, false, TlsSettings.ModeCertificate, true)]
    [InlineData(Profile, false, true, TlsSettings.UiAuto, false)]
    public void WizardRoutesForwardAndBackThroughOnlyTheSelectedPages(
        string mode, bool hasToken, bool protectedSettings, string tls, bool customRoots)
    {
        var properties = new DictionaryInstallerProperties
        {
            Values =
            {
                ["LicenseAccepted"] = "1",
                [SettingsHandoff.TunnelUiModeProperty] = mode,
                [SettingsHandoff.TunnelProfileHasTokenProperty] = hasToken ? "1" : "",
                [SettingsHandoff.ProtectedProperty] = protectedSettings ? "1" : "",
                [protectedSettings ? SettingsHandoff.TlsUiModeProperty : SettingsHandoff.TlsModeProperty] = tls,
                [SettingsHandoff.RootsModeProperty] = customRoots ? RootSettings.ModeCustom : RootSettings.ModeFixed
            }
        };
        var path = new List<string> { "LicenseAgreementDlg", "VestigoTunnelDlg" };
        if (mode == Profile)
        {
            if (!hasToken) path.Add("VestigoAuthDlg");
        }
        else
        {
            path.AddRange(["VestigoAccessDlg", "VestigoAuthDlg", "VestigoTlsDlg"]);
            if (tls is TlsSettings.ModeCertificate or TlsSettings.UiCertificate) path.Add("VestigoTlsCertDlg");
        }
        path.Add("VestigoRootsDlg");
        if (!customRoots) path.Add("VestigoRootsAccessDlg");
        path.Add("CustomizeDlg");

        for (int i = 1; i < path.Count; i++)
        {
            Assert.Equal(path[i], Destination(path[i - 1], "Next", properties));
            Assert.Equal(path[i - 1], Destination(path[i], "Back", properties));
        }
    }

    [Fact]
    public void TunnelPageOffersOnlyThreeChoicesAndNoLegacyFields()
    {
        Assert.Equal([TunnelSettings.Off, Profile, TunnelSettings.Keep], RadioValues(Control("VestigoTunnelDlg", "TunnelMode")));
        string[] dialogs = Ui.Elements(Wix + "Dialog").Select(dialog => (string)dialog.Attribute("Id")!).ToArray();
        Assert.DoesNotContain("VestigoTunnelPairDlg", dialogs);
        Assert.DoesNotContain("VestigoTunnelManualDlg", dialogs);
        string[] bound = Ui.Descendants(Wix + "Control").Select(control => (string?)control.Attribute("Property"))
            .OfType<string>().Where(TunnelSettings.Properties.Contains).ToArray();
        Assert.Equal([TunnelSettings.Profile], bound);
    }

    [Fact]
    public void TunnelPageIsMarkedAsBeta()
    {
        Assert.EndsWith("Remote tunnel (Beta)", (string)Control("VestigoTunnelDlg", "Title").Attribute("Text")!);
        string style = (string)Assert.Single(Ui.Elements(Wix + "TextStyle")).Attribute("Id")!;
        Assert.Equal("{\\" + style + "}Beta feature", (string?)Control("VestigoTunnelDlg", "BetaTitle").Attribute("Text"));
        Assert.Contains("in beta", (string?)Control("VestigoTunnelDlg", "BetaNote").Attribute("Text"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(TunnelSettings.Off, false, false)]
    [InlineData(TunnelSettings.Keep, true, false)]
    [InlineData(Profile, false, true)]
    [InlineData(Profile, true, true)]
    public void ProfileChoiceShowsTheFilePickerAndRequiresAToken(string mode, bool protectedSettings, bool forced)
    {
        var properties = new DictionaryInstallerProperties
        {
            Values =
            {
                [SettingsHandoff.TunnelUiModeProperty] = mode,
                [SettingsHandoff.ProtectedProperty] = protectedSettings ? "1" : "",
                [SettingsHandoff.TunnelAuthUiModeProperty] = ListenSettings.UiAuthKeep
            }
        };
        foreach (string control in new[] { "ProfileLabel", "ProfileEdit", "ProfileBrowse", "ProfileHint" })
            Assert.Equal(forced, Visible("VestigoTunnelDlg", control, properties));
        Assert.Equal(!forced, Visible("VestigoTunnelDlg", "Requirements", properties));
        Assert.True(Visible("VestigoTunnelDlg", "BetaTitle", properties));
        Assert.True(Visible("VestigoTunnelDlg", "BetaNote", properties));
        AssertBodyFitsWithoutOverlap("VestigoTunnelDlg", properties);
        Assert.Equal(!protectedSettings, Visible("VestigoAccessDlg", "ListenChoice", properties));
        Assert.Equal(protectedSettings, Visible("VestigoAccessDlg", "ProtectedListenChoice", properties));
        Assert.Equal(!forced && !protectedSettings, Visible("VestigoAuthDlg", "AuthChoice", properties));
        Assert.Equal(!forced && protectedSettings, Visible("VestigoAuthDlg", "ProtectedAuthChoice", properties));
        Assert.Equal(forced && protectedSettings, Visible("VestigoAuthDlg", "ProtectedTunnelAuthChoice", properties));
        Assert.Equal(forced && !protectedSettings, Visible("VestigoAuthDlg", "TunnelTokenEdit", properties));
        properties.Set(SettingsHandoff.TunnelAuthUiModeProperty, ListenSettings.UiAuthReplace);
        Assert.Equal(forced, Visible("VestigoAuthDlg", "TunnelTokenEdit", properties));
        Assert.Equal([ListenSettings.UiAuthKeep, ListenSettings.UiAuthReplace],
            RadioValues(Control("VestigoAuthDlg", "ProtectedTunnelAuthChoice")));
        Assert.Equal(!protectedSettings, Visible("VestigoTlsDlg", "TlsChoice", properties));
        Assert.Equal(protectedSettings, Visible("VestigoTlsDlg", "ProtectedTlsChoice", properties));
    }

    [Fact]
    public void FilePickersPublishOnlySuccessfulSelections()
    {
        string[] fields =
        [
            TunnelSettings.Profile,
            SettingsHandoff.TlsCertPathProperty, SettingsHandoff.TlsKeyPathProperty,
            SettingsHandoff.TlsCertPasswordFileProperty
        ];
        var pickerButtons = Ui.Descendants(Wix + "Control").Where(control =>
            control.Elements(Wix + "Publish").Any(action => (string?)action.Attribute("Value") == "VestigoBrowseFile")).ToArray();
        Assert.Equal(fields.Length, pickerButtons.Length);
        foreach (string field in fields)
        {
            Assert.NotNull(FileBrowseSpec.For(field));
            XElement button = Assert.Single(pickerButtons, control =>
                control.Elements(Wix + "Publish").Any(action => (string?)action.Attribute("Value") == field));
            XElement[] actions = button.Elements(Wix + "Publish").ToArray();
            Assert.Equal(field, (string?)actions[2].Attribute("Property"));
            Assert.Equal(FileBrowseSpec.Selection, (string?)actions[2].Attribute("Condition"));
            Assert.Equal("{}", (string?)actions[3].Attribute("Value"));
        }
        Assert.Contains("*.json", FileBrowseSpec.For(TunnelSettings.Profile)!.Filter, StringComparison.Ordinal);
        Assert.Null(FileBrowseSpec.For(TunnelSettings.PairingCodeFile));
        Assert.Null(FileBrowseSpec.For(TunnelSettings.Secret));
    }

    [Fact]
    public void ProfileIsCapturedAndValidatedBeforeNavigating()
    {
        var actions = Control("VestigoTunnelDlg", "Next").Elements(Wix + "Publish").OrderBy(Order).ToArray();
        Assert.Equal(SettingsHandoff.TunnelUiAppliedProperty, (string?)actions[0].Attribute("Property"));
        Assert.Equal(SettingsHandoff.ValidateTunnelDetails, (string?)actions[1].Attribute("Value"));
        Assert.Equal("VestigoCaptureTunnelFiles", (string?)actions[2].Attribute("Value"));
        Assert.Equal("VestigoApplyUiChoice", (string?)actions[3].Attribute("Value"));
        Assert.Equal("VESTIGO_INPUT_ERROR = \"\"", (string?)actions[3].Attribute("Condition"));
        Assert.Equal("SpawnDialog", (string?)actions[4].Attribute("Event"));
        Assert.All(actions.Skip(5), item =>
            Assert.Contains("VESTIGO_INPUT_ERROR = \"\"", (string?)item.Attribute("Condition"), StringComparison.Ordinal));
    }

    [Fact]
    public void RootsNextPerformsFinalTunnelValidationBeforeNavigating()
    {
        XElement[] events = Control("VestigoRootsDlg", "Next").Elements(Wix + "Publish").ToArray();
        XElement validation = Assert.Single(events, item =>
            (string?)item.Attribute("Property") == SettingsHandoff.ValidateTunnelProperty);
        Assert.Equal("1", (string?)validation.Attribute("Value"));
        XElement apply = Assert.Single(events, item => (string?)item.Attribute("Event") == "DoAction");
        Assert.True(Order(validation) < Order(apply));
        Assert.All(events.Where(item => (string?)item.Attribute("Event") == "NewDialog"), item =>
        {
            Assert.True(Order(apply) < Order(item));
            Assert.Contains("VESTIGO_INPUT_ERROR = \"\"", (string?)item.Attribute("Condition"), StringComparison.Ordinal);
        });
    }

    private static string Destination(string dialog, string button, IInstallerProperties properties)
    {
        XElement? authoredDialog = Ui.Elements(Wix + "Dialog").SingleOrDefault(element => (string?)element.Attribute("Id") == dialog);
        IEnumerable<XElement> events = authoredDialog is null
            ? Ui.Elements(Wix + "Publish").Where(item => (string?)item.Attribute("Dialog") == dialog &&
                (string?)item.Attribute("Control") == button)
            : Control(dialog, button).Elements(Wix + "Publish");
        return (string)Assert.Single(events.Where(item => (string?)item.Attribute("Event") == "NewDialog" &&
            Matches((string?)item.Attribute("Condition"), properties))).Attribute("Value")!;
    }

    private static XElement Dialog(string id) =>
        Ui.Elements(Wix + "Dialog").Single(dialog => (string?)dialog.Attribute("Id") == id);

    private static XElement Control(string dialog, string id) =>
        Dialog(dialog).Elements(Wix + "Control").Single(control => (string?)control.Attribute("Id") == id);

    private static string[] RadioValues(XElement control) =>
        control.Descendants(Wix + "RadioButton").Select(radio => (string)radio.Attribute("Value")!).ToArray();

    private static bool Visible(string dialog, string id, IInstallerProperties properties) =>
        Visible(Control(dialog, id), properties);

    private static bool Visible(XElement control, IInstallerProperties properties)
    {
        string? show = (string?)control.Attribute("ShowCondition");
        string? hide = (string?)control.Attribute("HideCondition");
        if (show is null) return (string?)control.Attribute("Hidden") != "yes";
        bool visible = Matches(show, properties);
        Assert.NotEqual(visible, Matches(hide, properties));
        return visible;
    }

    private static void AssertBodyFitsWithoutOverlap(string dialog, IInstallerProperties properties)
    {
        int top = (int)Control(dialog, "BannerLine").Attribute("Y")!;
        int bottom = (int)Control(dialog, "BottomLine").Attribute("Y")!;
        var body = Dialog(dialog).Elements(Wix + "Control")
            .Where(control => Visible(control, properties))
            .Select(control => (Id: (string)control.Attribute("Id")!, X: (int)control.Attribute("X")!,
                Y: (int)control.Attribute("Y")!, W: (int)control.Attribute("Width")!, H: (int)control.Attribute("Height")!))
            .Where(box => box.Y > top && box.Y < bottom).ToArray();
        foreach (var a in body)
        {
            Assert.True(a.Y + a.H <= bottom, $"{a.Id} extends past the dialog body.");
            foreach (var b in body.Where(b => b.Id != a.Id))
                Assert.False(a.X < b.X + b.W && b.X < a.X + a.W && a.Y < b.Y + b.H && b.Y < a.Y + a.H,
                    $"{a.Id} overlaps {b.Id}.");
        }
    }

    private static int Order(XElement publish) => (int)publish.Attribute("Order")!;

    // Evaluate the subset used by this wizard: string comparisons, boolean operators and bare property tests.
    private static bool Matches(string? condition, IInstallerProperties properties)
    {
        if (condition is null) return true;
        using var expressions = new DataTable();
        string comparison = Regex.Replace(condition, """("[^"]*")|(\b[A-Za-z_][A-Za-z0-9_]*\b)""", match =>
        {
            if (match.Groups[1].Success) return Quote(match.Value[1..^1]);
            return match.Value switch
            {
                "AND" or "OR" or "NOT" => match.Value,
                "Installed" => properties.Get(match.Value) == "1" ? "true" : "false",
                _ => Quote(properties.Get(match.Value))
            };
        });
        return (bool)expressions.Compute(comparison, "");
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
