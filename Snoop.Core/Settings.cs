// ReSharper disable once CheckNamespace

namespace Snoop.Core;

using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Xml.Serialization;
using JetBrains.Annotations;
using Snoop.Infrastructure;
using Snoop.Views.DebugListenerTab;

[Serializable]
public sealed class Settings : SettingsBase<Settings>
{
    public const string ComfortableDensity = "Comfortable";
    public const string CompactDensity = "Compact";

    private static readonly XmlSerializer serializer = new(typeof(Settings));
    private readonly bool appliesTheme;

    private bool clearAfterDelve = true;
    private bool useRegex = false;
    private int maximumTrackedEvents = 100;
    private bool showDefaults = true;
    private bool showPreviewer;
    private bool isDefaultSettingsFile;
    private ThemeMode themeMode;
    private string workbenchDensity = ComfortableDensity;

    public Settings()
        : this(appliesTheme: false)
    {
    }

    private Settings(bool appliesTheme)
    {
        this.appliesTheme = appliesTheme;
        this.SettingsFile = SettingsHelper.GetSettingsFileForCurrentApplication();
    }

    public static Settings Default { get; } = new Settings(appliesTheme: true).Load();

    protected override XmlSerializer Serializer => serializer;

    [XmlIgnore]
    public bool IsDefaultSettingsFile
    {
        get => this.isDefaultSettingsFile;
        set
        {
            if (value == this.isDefaultSettingsFile)
            {
                return;
            }

            this.isDefaultSettingsFile = value;
            this.OnPropertyChanged();
        }
    }

    public bool ShowDefaults
    {
        get => this.showDefaults;
        set
        {
            if (value == this.showDefaults)
            {
                return;
            }

            this.showDefaults = value;
            this.OnPropertyChanged();
        }
    }

    public bool ShowPreviewer
    {
        get => this.showPreviewer;
        set
        {
            if (value == this.showPreviewer)
            {
                return;
            }

            this.showPreviewer = value;
            this.OnPropertyChanged();
        }
    }

    public bool ClearAfterDelve
    {
        get => this.clearAfterDelve;
        set
        {
            if (value == this.clearAfterDelve)
            {
                return;
            }

            this.clearAfterDelve = value;
            this.OnPropertyChanged();
        }
    }

    public bool UseRegex
    {
        get => this.useRegex;
        set
        {
            if (value == this.useRegex)
            {
                return;
            }

            this.useRegex = value;
            this.OnPropertyChanged();
        }
    }

    public WINDOWPLACEMENT? SnoopUIWindowPlacement { get; set; }

    public WINDOWPLACEMENT? ZoomerWindowPlacement { get; set; }

    public string? WorkbenchTreeFraction { get; set; }

    public string? WorkbenchDiagnosticsFraction { get; set; }

    public string? WorkbenchTreeWidth { get; set; }

    public string? WorkbenchPropertiesWidth { get; set; }

    public string? WorkbenchDiagnosticsHeight { get; set; }

    public bool WorkbenchTreeCollapsed { get; set; }

    public bool WorkbenchPropertiesCollapsed { get; set; }

    public bool WorkbenchDiagnosticsCollapsed { get; set; }

    public ObservableCollection<PropertyFilterSet> UserDefinedPropertyFilterSets { get; private set; } = new();

    public ObservableCollection<SnoopSingleFilter> SnoopDebugFilters { get; private set; } = new();

    public ObservableCollection<EventTrackerSettingsItem> EventTrackers { get; private set; } = new();

    public int MaximumTrackedEvents
    {
        get => this.maximumTrackedEvents;
        set
        {
            if (value == this.maximumTrackedEvents)
            {
                return;
            }

            this.maximumTrackedEvents = value;
            this.OnPropertyChanged();
        }
    }

    public ThemeMode ThemeMode
    {
        get => this.themeMode;
        set
        {
            this.themeMode = value;
            this.OnPropertyChanged();
            if (this.appliesTheme)
            {
                ThemeManager.Current.ApplyTheme(value);
            }
        }
    }

    public void SaveWorkbenchAppearance(ThemeMode? themeMode, string? density)
        => this.UpdateSettingsFile(settings =>
        {
            if (themeMode is { } theme)
            {
                settings.ThemeMode = theme;
            }

            if (density is not null)
            {
                settings.WorkbenchDensity = density;
            }
        });

    public string WorkbenchDensity
    {
        get => this.workbenchDensity;
        set
        {
            var density = string.Equals(value, CompactDensity, StringComparison.OrdinalIgnoreCase)
                ? CompactDensity
                : ComfortableDensity;
            if (this.workbenchDensity == density)
            {
                return;
            }

            this.workbenchDensity = density;
            this.OnPropertyChanged();
        }
    }

    protected override void UpdateWith(Settings settings)
    {
        this.ThemeMode = settings.ThemeMode;
        this.WorkbenchDensity = settings.WorkbenchDensity;
        this.ShowDefaults = settings.ShowDefaults;
        this.ShowPreviewer = settings.ShowPreviewer;
        this.ClearAfterDelve = settings.ClearAfterDelve;
        this.UseRegex = settings.UseRegex;
        this.MaximumTrackedEvents = settings.MaximumTrackedEvents;

        this.SnoopUIWindowPlacement = settings.SnoopUIWindowPlacement;
        this.ZoomerWindowPlacement = settings.ZoomerWindowPlacement;
        this.WorkbenchTreeFraction = settings.WorkbenchTreeFraction;
        this.WorkbenchDiagnosticsFraction = settings.WorkbenchDiagnosticsFraction;
        this.WorkbenchTreeWidth = settings.WorkbenchTreeWidth;
        this.WorkbenchPropertiesWidth = settings.WorkbenchPropertiesWidth;
        this.WorkbenchDiagnosticsHeight = settings.WorkbenchDiagnosticsHeight;
        this.WorkbenchTreeCollapsed = settings.WorkbenchTreeCollapsed;
        this.WorkbenchPropertiesCollapsed = settings.WorkbenchPropertiesCollapsed;
        this.WorkbenchDiagnosticsCollapsed = settings.WorkbenchDiagnosticsCollapsed;

        this.UserDefinedPropertyFilterSets.UpdateWith(settings.UserDefinedPropertyFilterSets);
        this.SnoopDebugFilters.UpdateWith(settings.SnoopDebugFilters);
        this.EventTrackers.UpdateWith(settings.EventTrackers);
    }

    [NotifyPropertyChangedInvocator]
    protected override void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);

        if (propertyName == nameof(this.SettingsFile))
        {
            this.IsDefaultSettingsFile = Path.GetFileName(this.SettingsFile).Equals("DefaultSettings.xml", StringComparison.OrdinalIgnoreCase);
        }
    }
}

[PublicAPI]
public enum ThemeMode
{
    Auto = 0,
    Dark = 1,
    Light = 2
}
