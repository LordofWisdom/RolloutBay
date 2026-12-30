using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using RolloutBay.Application.Appearance;
using RolloutBay.Application.Localization;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>A wrong DynamicResource key fails silently at runtime, so the XAML files are checked as text.</summary>
public sealed class DesktopXamlTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    // Text boxes are not listed: their border changes color when they have the focus.
    private static readonly string[] FocusableControls =
        ["Button", "ToggleButton", "RadioButton", "CheckBox", "ComboBox", "ComboBoxItem", "ListBoxItem", "DataGridCell"];

    [Fact]
    public void EveryResourceKeyInXaml_IsDefined()
    {
        var files = LoadXaml();
        var shared = Keys(files["App.xaml"])
            .Concat(Keys(files["Brand.xaml"]))
            .Concat(ThemePalette.Colors.Select(c => c.Key))
            .Append("ModalScrimBrush")
            .ToHashSet(StringComparer.Ordinal);

        var missing = files.SelectMany(file =>
        {
            var known = Keys(file.Value).Concat(shared).ToHashSet(StringComparer.Ordinal);
            return Regex.Matches(file.Value.ToString(), @"\{(?:Static|Dynamic)Resource (\w+)\}")
                .Select(m => m.Groups[1].Value)
                .Where(key => !known.Contains(key))
                .Select(key => $"{file.Key}: {key}");
        });

        Assert.Empty(missing.Distinct());
    }

    /// <summary>Windows does not show the update notification of a program without an icon.</summary>
    [Theory]
    [InlineData("RolloutBay.Desktop")]
    [InlineData("RolloutBay.Worker")]
    [InlineData("RolloutBay.Cli")]
    public void EveryProgram_HasTheIcon(string project)
    {
        var folder = Path.Combine(RepositoryRoot(), "src", project);
        var icon = XDocument.Load(Path.Combine(folder, project + ".csproj")).Descendants("ApplicationIcon").Single().Value;

        var bytes = File.ReadAllBytes(Path.Combine(folder, icon));
        var sizes = Enumerable.Range(0, BitConverter.ToUInt16(bytes, 4)).Select(i => (int)bytes[6 + (16 * i)]).ToList();

        Assert.Contains(16, sizes);
        Assert.Contains(32, sizes);
        Assert.Contains(0, sizes); // 256 pixels
    }

    [Fact]
    public void EveryStyleOfAFocusableControl_ShowsTheFocusRing()
    {
        var missing = LoadXaml().SelectMany(file => file.Value.Descendants()
            .Where(e => e.Name.LocalName == "Style"
                && FocusableControls.Contains((string?)e.Attribute("TargetType"))
                && e.Attribute("BasedOn") is null
                && !e.Elements().Any(s => (string?)s.Attribute("Property") == "FocusVisualStyle"
                    && (string?)s.Attribute("Value") == "{StaticResource FocusRingStyle}"))
            .Select(e => $"{file.Key}: {(string?)e.Attribute(X + "Key") ?? "implicit"} {(string?)e.Attribute("TargetType")}"));

        Assert.Empty(missing);
    }

    [Fact]
    public void EveryInputField_HasANameForScreenReaders()
    {
        var missing = LoadXaml().Where(file => file.Key != "App.xaml").SelectMany(file => file.Value.Descendants()
            .Where(e => e.Name.LocalName is "TextBox" or "PasswordBox" or "ComboBox" && e.Attribute("AutomationProperties.Name") is null)
            .Select(e => $"{file.Key}: {e.Attributes().First()}"));

        Assert.Empty(missing);
    }

    [Fact]
    public void EveryButton_HasAnAppStyleOrTheFocusRing()
    {
        var missing = LoadXaml().SelectMany(file => file.Value.Descendants()
            .Where(e => e.Name.LocalName == "Button"
                && e.Attribute("Style") is null
                && (string?)e.Attribute("FocusVisualStyle") != "{StaticResource FocusRingStyle}"
                && !e.Elements().Any(c => c.Name.LocalName == "Button.Style"))
            .Select(e => $"{file.Key}: {(string?)e.Attribute("Content") ?? (string?)e.Attribute("Command")}"));

        Assert.Empty(missing);
    }

    /// <summary>A button whose content is drawn has no name for screen readers unless it is given one.</summary>
    [Fact]
    public void EveryButtonWithDrawnContent_HasAName()
    {
        var missing = LoadXaml().Where(file => file.Key != "App.xaml").SelectMany(file => file.Value.Descendants()
            .Where(e => e.Name.LocalName is "Button" or "ToggleButton"
                && e.Attribute("Content") is null
                && e.Attribute("AutomationProperties.Name") is null)
            .Select(e => $"{file.Key}: {(string?)e.Attribute("Command") ?? (string?)e.Attribute(X + "Name")}"));

        Assert.Empty(missing);
    }

    /// <summary>Without a name, a screen reader reads the class name of a tab page and nothing at all for a check box with a panel inside.</summary>
    [Fact]
    public void EveryTabPageAndDrawnCheckBox_HasAName()
    {
        string[] panels = ["StackPanel", "DockPanel", "WrapPanel", "Grid"];
        var missing = LoadXaml().SelectMany(file => file.Value.Descendants()
            .Where(e => e.Name.LocalName == "TabItem"
                || (e.Name.LocalName == "CheckBox" && e.Elements().Any(child => panels.Contains(child.Name.LocalName))))
            .Where(e => e.Attribute("AutomationProperties.Name") is null)
            .Select(e => $"{file.Key}: {e.Name.LocalName} {(string?)e.Attribute("IsChecked")}"));

        Assert.Empty(missing);
    }

    /// <summary>Otherwise a screen reader reads the class name of the view model for every row.</summary>
    [Fact]
    public void EveryTable_NamesItsRowsForScreenReaders()
    {
        var missing = LoadXaml().SelectMany(file => file.Value.Descendants()
            .Where(e => e.Name.LocalName == "DataGrid"
                && !e.Elements().Where(c => c.Name.LocalName == "DataGrid.RowStyle").Descendants()
                    .Any(s => (string?)s.Attribute("Property") == "AutomationProperties.Name"))
            .Select(e => $"{file.Key}: {(string?)e.Attribute("ItemsSource")}"));

        Assert.Empty(missing);
    }

    /// <summary>Before a set is shown nothing asks about unsaved text, so nothing may be typed.</summary>
    /// <summary>1920 x 1080 at 200 percent leaves 960 x 492; a larger minimum would push the install button off the screen.</summary>
    [Fact]
    public void Window_FitsASmallScreen()
    {
        var window = LoadXaml()["MainWindow.xaml"].Root!;

        Assert.InRange((int)window.Attribute("MinHeight")!, 1, 492);
        Assert.InRange((int)window.Attribute("MinWidth")!, 1, 960);
    }

    [Fact]
    public void EveryScrollAreaAndPageHolderThatTakesTheFocus_HasAName() =>
        Assert.All(
            LoadXaml().Where(f => f.Key != "App.xaml").SelectMany(f => f.Value.Descendants())
                .Where(e => e.Name.LocalName is "ScrollViewer" or "TabControl" or "ListBox" && (string?)e.Attribute("Focusable") != "False"),
            e => Assert.True(e.Attributes().Any(a => a.Name.LocalName == "AutomationProperties.Name"), e.ToString()[..Math.Min(200, e.ToString().Length)]));

    /// <summary>The catalog stores Turkish category names; an English screen must not show them.</summary>
    [Fact]
    public void EveryCategoryOfTheCatalog_HasAnEnglishName()
    {
        using var catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "catalog", "online-office-catalog.json")));
        var categories = Values(catalog.RootElement).Distinct(StringComparer.Ordinal).ToList();

        Assert.True(categories.Count > 10);
        Assert.All(categories, c => Assert.NotEqual(c, FilterLabels.Display(c, isTurkish: false)));

        static IEnumerable<string> Values(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Values),
            JsonValueKind.Object => element.EnumerateObject().SelectMany(p =>
                p.NameEquals("category") ? [p.Value.GetString()!] : Values(p.Value)),
            _ => []
        };
    }

    [Fact]
    public void EveryCategoryOnScreen_IsTranslated() =>
        Assert.All(
            LoadXaml().Values.SelectMany(d => d.Descendants()).Where(e => e.Name.LocalName is "TextBlock" or "Run"),
            e => Assert.DoesNotMatch(@"^\{Binding Category[,}]", e.Attribute("Text")?.Value ?? string.Empty));

    [Fact]
    public void SetForm_IsClosedUntilASetIsShown()
    {
        var name = LoadXaml()["ProfilesView.xaml"].Descendants().Single(e => (string?)e.Attribute(X + "Name") == "NameBox");
        Assert.Contains(name.Ancestors(), e => (string?)e.Attribute("IsEnabled") == "{Binding CanEditSet}");
    }

    [Fact]
    public void ListsWithTranslatedTexts_KeepTheirChoice_WhenTheLanguageChanges()
    {
        // The list is replaced, but the position stays the same number: WPF then leaves the box empty.
        var byPosition = LoadXaml().Values.SelectMany(d => d.Descendants())
            .Where(e => e.Name.LocalName == "ComboBox" && e.Attribute("SelectedIndex") is not null)
            .Select(e => e.Attribute("ItemsSource")?.Value);
        Assert.Equal(["{Binding UpdateHourOptions}"], byPosition);
    }

    [Theory]
    [InlineData("ItemViewModels.cs", "DriveOptionViewModel", "DisplayLabel")]
    [InlineData("UpdateRowViewModel.cs", "UpdateDayOption", "Label")]
    [InlineData("UpdateRowViewModel.cs", "NumberOption", "Label")]
    public void ChoicesInABox_TellScreenReadersTheirText(string file, string type, string text)
    {
        // Windows reads ToString(), not the text on the screen; without it a class name is spoken.
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "RolloutBay.Desktop", "ViewModels", file));
        var body = source[System.Text.RegularExpressions.Regex.Match(source, $@"(class|record) {type}\b").Index..];
        var next = body.IndexOf("\npublic ", StringComparison.Ordinal);
        Assert.Contains($"public override string ToString() => {text};", next < 0 ? body : body[..next], StringComparison.Ordinal);
    }

    private static IEnumerable<string> Keys(XDocument document) =>
        document.Descendants().Select(e => (string?)e.Attribute(X + "Key")).OfType<string>();

    internal static string RepositoryRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "RolloutBay.sln"))) root = root.Parent!;
        return root.FullName;
    }

    private static Dictionary<string, XDocument> LoadXaml()
    {
        var desktop = Path.Combine(RepositoryRoot(), "src", "RolloutBay.Desktop");
        var files = Directory.GetFiles(desktop, "*.xaml")
            .Concat(Directory.GetFiles(Path.Combine(desktop, "Views"), "*.xaml"))
            .Concat(Directory.GetFiles(Path.Combine(desktop, "Themes"), "*.xaml"))
            .ToDictionary(path => Path.GetFileName(path)!, path => XDocument.Load(path), StringComparer.Ordinal);
        Assert.True(files.Count >= 10, $"Only {files.Count} XAML files were found in {desktop}.");
        return files;
    }
}
