using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using P1.C1.Core.DestinationProcessing;
using P1.C1.Core.ModelEntities;
using P1.C1.Framework.Win10.ToastNotifications.Templates;

internal enum ViewerFailureKind
{
    InputProfileUnavailable,
    NativeDevelopmentTimedOut,
    RendererTimedOut,
    RendererConnectionLost,
    DeviceLost,
    MemoryLimit,
    RequiredFileUnavailable,
    ProcessingFailure,
}

internal sealed partial class SpatialPreview : IDisposable
{
    private const int InitialPreviewLongEdge = 1200;
    private const int DragSettleDelay = 220;
    private const string WaitingForGpuMessage = "Waiting for GPU rendering capacity…";
    private const int UnavailablePreviewRetentionMs = 1500;
    private const string ExportFailureTitleSuffix = " · Export failed";
    private static readonly Choice[] PreviewSizes =
    {
        new("native", "Native resolution"), new("auto", "Auto (up to 4096 px)"), new("4096", "4096 px"),
        new("3072", "3072 px"), new("2560", "2560 px"),
        new("2048", "2048 px"), new("1600", "1600 px"), new("1200", "1200 px"), new("900", "900 px"), new("720", "720 px"),
    };
    private static readonly DragSize[] DragSizes =
    {
        new(0, "Off"), new(720, "720 px"), new(1200, "1200 px"), new(1600, "1600 px"),
        new(2048, "2048 px"), new(2560, "2560 px"),
    };
    private static readonly DragSize DefaultDragSize = DragSizes[2];
    private readonly object window;
    private readonly ICaptureOneDocument document;
    private readonly Func<Guid, VariantLook> readBatchLook;
    private readonly Func<LookSettings?> getSettings;
    private readonly Func<string, double> readFilmNumber;
    private string? spectralMethod;
    private readonly Func<Guid, bool> useSelectedLook;
    private readonly Dictionary<string, NativeSlider> values = new();
    private readonly Dictionary<string, ComboBox> choices = new();
    private readonly Dictionary<string, CheckBox> toggles = new();
    private readonly List<FrameworkElement> printOnlyControls = new();
    private bool printing = true;
    private readonly TextBlock status = new() { Margin = new Thickness(0, 5, 0, 3), TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly ViewerPreview viewer;
    private readonly ExportJobJournal exportJobs;
    private static readonly ConditionalWeakTable<ICaptureOneDocument, ExportActivity> ExportActivities = new();
    private readonly ExportActivity exportActivity;
    private Func<bool> showExportFailureNotice = ShowNativeExportFailureNotice;
    private readonly ViewportQuality viewportQuality = new();
    private readonly ViewerHistogramControl histogram = new();
    private readonly ViewerRenderSession<OpticalRenderer> renderSession = new(() => new OpticalRenderer(nativePreview: true));
    private bool dragging;
    private int dragGesture;
    private long lastDragChange;
    private NativeImageRevision? failedRevision;
    private ViewerFailureKind? lastFailure;
    private readonly PreviewRendererRetry<(Guid Variant, int Generation, NativeImageRevision Source)> rendererRetry = new();
    private PreviewInputSpace? failedSpace;
    private readonly ComboBox inputSpace = new()
    {
        DisplayMemberPath = nameof(OpticalInput.Label),
        ItemsSource = OpticalControls.Inputs,
        SelectedIndex = 0,
    };
    private readonly Dictionary<PreviewInputSpace, string> unavailableInputProfiles = new();
    private readonly ComboBox outputSpace = new() { DisplayMemberPath = nameof(OpticalOption.Label), ItemsSource = OpticalControls.Outputs, SelectedIndex = 0 };
    private readonly ComboBox opticsInputSpace = new() { DisplayMemberPath = nameof(OpticalInput.Label), ItemsSource = OpticalControls.Inputs, SelectedIndex = 0 };
    private readonly ComboBox opticsOutputSpace = new() { DisplayMemberPath = nameof(OpticalOption.Label), ItemsSource = OpticalControls.Outputs, SelectedIndex = 0 };
    private readonly StackPanel filmColorControls = new();
    private readonly StackPanel opticsColorControls = new();
    private readonly StackPanel opticsManualColorControls = new();
    private readonly List<(string? Key, FrameworkElement View)> opticsSections = new();
    private bool opticsOnly;
    private readonly ComboBox previewSize = new() { DisplayMemberPath = nameof(Choice.Label), ItemsSource = PreviewSizes, SelectedIndex = 0 };
    private readonly ComboBox dragPreviewSize = new()
    {
        DisplayMemberPath = nameof(DragSize.Label),
        ItemsSource = DragSizes,
        SelectedItem = DefaultDragSize,
        ToolTip = "Long edge of the temporary frame while dragging when the selected Viewer resolution is higher.",
    };
    private readonly CheckBox showSource = new() { Content = "Show source", Margin = new Thickness(0, 4, 0, 1),
        IsEnabled = false, Focusable = true, IsTabStop = true };
    private readonly Button holdCompare = new() { Content = "Hold to compare", Margin = new Thickness(8, 4, 0, 1) };
    private static readonly DependencyPropertyDescriptor ComparePress = DependencyPropertyDescriptor.FromProperty(Button.IsPressedProperty, typeof(Button));
    private readonly Button savePreview = new() { Content = "Save preview PNG…", Margin = new Thickness(0, 4, 0, 1), HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = false };
    private readonly Button retryViewer = new()
    {
        Content = "Retry Viewer",
        Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new Thickness(0, 4, 0, 1),
        ToolTip = "Try again with the current photo and saved film settings.",
    };
    private readonly CheckBox fastSynthesis = new()
    {
        Focusable = true,
        IsTabStop = true,
        Content = "Draft synthesis preview",
        ToolTip = "Uses up to two samples. Draft grain can look substantially noisier. Uncheck to see your selected sampling quality.",
        Margin = new Thickness(0, 4, 0, 1),
    };
    private bool queued;
    private bool loading;
    private bool enabled;
    private Guid? activeVariant;
    private BitmapSource? viewerFrame;
    private PreviewInputSpace? checkedProfileSpace;
    private string? checkedProfileHash;
    private long nextProfileCheck;

    private long nextViewerCheck;
    private bool viewportSeedPending = true;
    private int inputRevision;
    private string? failedSize;
    private bool frameCurrent;
    private bool saveInProgress;
    private ExportOperation? exportWork;
    private bool exportWasActive;
    private bool lutRenderActive;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TextBlock exportStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button cancelExport = new() { Content = "Cancel export", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button stopExportBatch = new() { Content = "Stop batch", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button retryExport = new() { Content = "Retry interrupted export…", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button resumeExportBatch = new() { Content = "Resume interrupted batch…", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button discardExportBatch = new() { Content = "Discard interrupted batch…", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
    private ExportReceipt? interruptedExport;
    private ExportBatchPlan? interruptedBatch;
    private bool disposed;
    private bool selectionUnavailable;
    private long? releaseUnavailablePreviewAt;
    private bool originalUnavailable;
    private string? previewDetail;

    private SpatialPreview(object window, ICaptureOneDocument document, Func<LookSettings?> getSettings, Func<Guid, bool> useSelectedLook,
        Func<Guid, VariantLook> readBatchLook, Func<string, double> readFilmNumber,
        ExportJobJournal exportJobs, Func<Guid, string?> readPreviewLookRevision)
    {
        this.window = window;
        this.document = document;
        this.readBatchLook = readBatchLook;
        this.getSettings = getSettings;
        this.readFilmNumber = readFilmNumber;
        this.useSelectedLook = useSelectedLook;
        this.exportJobs = exportJobs;
        exportActivity = ExportActivities.GetValue(document, static _ => new ExportActivity());
        viewer = new ViewerPreview(window, readPreviewLookRevision);
        viewer.StatusChanged += UpdateViewerStatus;
        viewer.LayoutChanged += OnViewerLayoutChanged;
        viewer.PixelChanged += histogram.SetSample;
        histogram.InspectionChanged += viewer.InspectPixels;
        histogram.ClippingChanged += viewer.ShowClipping;
        var liveControls = new StackPanel();
        liveControls.Children.Add(status);
        liveControls.Children.Add(retryViewer);
        var actions = new WrapPanel();
        actions.Children.Add(showSource);
        holdCompare.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(UIElement.IsEnabled)) { Source = showSource });
        AutomationProperties.SetHelpText(holdCompare, "Hold the mouse button or Space to show the developed source.");
        actions.Children.Add(holdCompare);
        ComparePress.AddValueChanged(holdCompare, OnComparePressChanged);
        savePreview.Margin = new Thickness(8, 4, 0, 1);
        actions.Children.Add(savePreview);
        liveControls.Children.Add(actions);
        AddResolutionControls(liveControls);
        liveControls.Children.Add(histogram.Section);
        LiveControls = liveControls;
        Element = Build();
        RefreshOpticalAvailability();
        var preferences = PanelPreferences.Current;
        loading = true;
        previewSize.SelectedItem = PreviewSizes.FirstOrDefault(x => x.Id == preferences.ViewerSize) ?? PreviewSizes[0];
        dragPreviewSize.SelectedItem = DragSizes.FirstOrDefault(x => x.LongEdge == preferences.DragSize) ?? DefaultDragSize;
        fastSynthesis.IsChecked = preferences.DraftSynthesis;
        loading = false;
        refresh.Tick += OnRefreshTick;
        showSource.Checked += (_, _) => RequestRefresh();
        showSource.Unchecked += (_, _) => RequestRefresh();
        savePreview.Click += async (_, _) => await SavePreviewAsync();
        retryViewer.Click += (_, _) =>
        {
            if (!enabled || disposed || failedRevision is null) return;
            rendererRetry.Reset();
            ResetViewportQuality();
            failedRevision = null;
            RequestRefresh();
        };
        var exportControls = new StackPanel();
        exportControls.Children.Add(exportStatus);
        exportControls.Children.Add(cancelExport);
        exportControls.Children.Add(stopExportBatch);
        exportControls.Children.Add(retryExport);
        exportControls.Children.Add(resumeExportBatch);
        exportControls.Children.Add(discardExportBatch);
        cancelExport.Click += (_, _) => exportActivity.Active?.Cancel();
        stopExportBatch.Click += (_, _) => exportActivity.StopBatch();
        retryExport.Click += async (_, _) => await RetryInterruptedExportAsync(ChooseExportDestination);
        resumeExportBatch.Click += async (_, _) => await ResumeExportBatchAsync(message => ConfirmExportAction(resumeExportBatch, message));
        discardExportBatch.Click += (_, _) =>
        {
            if (interruptedBatch is { } plan && ConfirmExportAction(discardExportBatch, "Discard this batch’s pending jobs? Existing files are preserved.")
                && !disposed && !OutputRenderActive && CloseBatchPlan(plan, discardPending: true))
                exportActivity.Report(null, "Interrupted batch discarded.");
        };
        ExportControls = exportControls;
        exportActivity.Changed += UpdateExportControls;
        UpdateExportControls();
    }

    internal FrameworkElement Element { get; }
    internal StackPanel EffectControls { get; } = new();
    internal bool EffectsEnabled => enabled;
    internal bool IndependentOpticsEnabled =>
        OpticalToggleEnabled(OpticalControls.DiffuseEnabled) || OpticalToggleEnabled(OpticalControls.LensEnabled);
    internal bool IndependentOpticsChangePixels =>
        OpticalControls.ChangesStandalonePixels(OpticalToggleEnabled, SelectedOpticalChoice, ReadNumber);
    internal FrameworkElement LiveControls { get; }
    internal FrameworkElement ExportControls { get; }

    internal void SetFilmColorMode(bool filmEnabled)
    {
        opticsOnly = !filmEnabled;
        filmColorControls.Visibility = filmEnabled ? Visibility.Visible : Visibility.Collapsed;
        opticsColorControls.Visibility = opticsOnly ? Visibility.Visible : Visibility.Collapsed;
        UpdateSectionVisibility();
    }

    private void UpdateSectionVisibility()
    {
        var diffuse = OpticalToggleEnabled(OpticalControls.DiffuseEnabled);
        var lens = OpticalToggleEnabled(OpticalControls.LensEnabled);
        var standalone = opticsOnly && (diffuse || lens);
        foreach (var (key, view) in opticsSections)
        {
            var visible = key switch
            {
                "optics-standalone-diffusion" => !standalone || diffuse,
                "optics-lens" => !standalone || lens,
                null => !standalone || diffuse, // film format sets the physical diffusion scale
                "optics-camera-diffusion" => !standalone && !diffuse,
                _ => !standalone,
            };
            view.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private OpticalColorEncoding CurrentColor() => OpticalControls.ResolveColor(opticsOnly,
        OpticalToggleEnabled(OpticalControls.OpticsOverride),
        (OpticalInput)(opticsOnly ? opticsInputSpace.SelectedItem : inputSpace.SelectedItem),
        (OpticalOption)(opticsOnly ? opticsOutputSpace.SelectedItem : outputSpace.SelectedItem));

    internal void SetPrintMode(bool printing)
    {
        this.printing = printing;
        foreach (var control in printOnlyControls)
        {
            control.IsEnabled = printing;
            var hint = printing ? null : OpticalControls.Binding.PrintOnlyHint;
            control.ToolTip = hint;
            AutomationProperties.SetItemStatus(control, hint ?? string.Empty);
        }
        RefreshOpticalAvailability();
    }
    internal string? VerifiedRendererAssets => renderSession.Renderer?.AssetContract ?? renderSession.DraftRenderer?.AssetContract;

    internal ViewerHealth Health => !enabled ? ViewerHealth.Disabled
        : failedRevision is not null ? ViewerHealth.ProcessingError
        : renderSession.Pending is not null || renderSession.PendingDraft is not null ? ViewerHealth.Rendering
        : viewer.HasPainted ? ViewerHealth.Visible : ViewerHealth.WaitingForImage;

    internal (int? SourceBitDepth, ViewerFailureKind? LastFailure) ReadViewerDiagnostics(Guid? variant) =>
        enabled && !selectionUnavailable && !originalUnavailable && variant is not null && activeVariant == variant
            ? (renderSession.Source?.BitDepth, lastFailure)
            : (null, null);

    internal event Action? SettingsChanged;
    internal event Action<bool>? SliderGestureActivity;
    private async void OnRefreshTick(object? sender, EventArgs args)
    {
        try { await RefreshAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!disposed) ClearFrame(error); }
    }

    public void Dispose() => Retire(keepAcceptedExport: false);

    internal void Retire(bool keepAcceptedExport)
    {
        if (disposed) return;
        disposed = true;
        enabled = false;
        lifetime.Cancel();
        lifetime.Dispose();
        exportActivity.Changed -= UpdateExportControls;
        if (!keepAcceptedExport && exportActivity.BatchActive)
            exportActivity.StopBatch(persist: false);
        if (!keepAcceptedExport || exportActivity.Active is { IsAccepted: false })
            exportActivity.Active?.Cancel();
        ClearPreview();
        refresh.Tick -= OnRefreshTick;
        ComparePress.RemoveValueChanged(holdCompare, OnComparePressChanged);
        viewer.StatusChanged -= UpdateViewerStatus;
        viewer.Dispose();
        histogram.Dispose();
    }
    internal bool CompareSource
    {
        get => showSource.IsChecked == true || holdCompare.IsPressed && holdCompare.IsEnabled;
        set => showSource.IsChecked = value;
    }

    private void OnComparePressChanged(object? sender, EventArgs args)
    {
        if (showSource.IsChecked != true) RequestRefresh();
    }
    private int DragLongEdge => ((DragSize)dragPreviewSize.SelectedItem).LongEdge;

    internal static SpatialPreview BuildForPanel(object window, ICaptureOneDocument document, Func<LookSettings?> getSettings,
        Func<Guid, bool> useSelectedLook, Func<Guid, VariantLook> readBatchLook, Func<string, double> readFilmNumber,
        ExportJobJournal exportJobs, Func<Guid, string?> readPreviewLookRevision) =>
        new(window, document, getSettings, useSelectedLook, readBatchLook, readFilmNumber, exportJobs, readPreviewLookRevision);

    internal void VerifyRendererOptions(RendererParameters renderer)
    {
        OpticalControls.VerifyRendererChoices(renderer);
        foreach (var number in OpticalControls.Parameters.Values.Select(binding => binding.Parameter).OfType<OpticalSlider>())
            values[number.Key].BindRenderer(renderer, OpticalControls.WorkerKey(number.Key), number.Integer);
        OpticalControls.VerifyRendererToggles(renderer);
    }

    internal Settings CaptureSettings()
    {
        var numbers = new Dictionary<string, double>();
        var selections = new Dictionary<string, string>();
        var switches = new Dictionary<string, bool>();
        foreach (var (key, slider) in values)
            numbers.Add(key, slider.Value);
        foreach (var key in choices.Keys)
            selections.Add(key, SelectedOpticalChoice(key));
        selections.Add("input-color", ((OpticalInput)inputSpace.SelectedItem).Id);
        selections.Add("output-color", ((OpticalOption)outputSpace.SelectedItem).Id);
        selections.Add(OpticalControls.OpticsInput, ((OpticalInput)opticsInputSpace.SelectedItem).Id);
        selections.Add(OpticalControls.OpticsOutput, ((OpticalOption)opticsOutputSpace.SelectedItem).Id);
        foreach (var (key, item) in toggles)
            switches.Add(key, item.IsChecked == true);
        return new Settings(numbers, selections, switches);
    }

    internal void LoadSettings(Settings? settings)
    {
        loading = true;
        try
        {
            LoadControlValues(settings);
        }
        finally
        {
            loading = false;
        }
        RefreshOpticalAvailability();
        RefreshOpticsColorControls();
        RequestRefresh();
    }

    internal void ValidateSettings(Settings settings)
    {
        foreach (var (key, value) in settings.Numbers)
            OpticalControls.ValidateNumber(key, value);
        foreach (var (key, value) in settings.Selections)
        {
            var valid = key switch
            {
                // Accept older looks without making hardware preferences part of a look again.
                "preview-size" => PreviewSizes.Any(x => x.Id == value),
                "drag-preview-size" => DragSizes.Any(x => x.LongEdge.ToString(CultureInfo.InvariantCulture) == value),
                _ => OpticalControls.HasChoice(key, value),
            };
            if (!valid) throw new InvalidDataException($"Unsupported saved optical choice: {key}={value}.");
        }
        foreach (var key in settings.Switches.Keys)
            if ((!OpticalControls.Parameters.TryGetValue(key, out var binding) || binding.Parameter is not OpticalToggle)
                && key is not ("show-source" or "draft-synthesis" or "quick-drag-preview"))
                throw new InvalidDataException($"Unsupported saved optical switch: {key}.");
    }

    private void LoadControlValues(Settings? settings)
    {
        foreach (var binding in OpticalControls.Parameters.Values)
        {
            switch (binding.Parameter)
            {
                case OpticalSlider number:
                    var amount = settings?.Numbers?.GetValueOrDefault(number.Key, number.Initial) ?? number.Initial;
                    values[number.Key].Value = number.Contains(amount) ? amount : number.Initial;
                    break;
                case OpticalChoice choice:
                    var id = settings?.Selections?.GetValueOrDefault(choice.Key) ?? choice.Default;
                    choices[choice.Key].SelectedItem = choice.Options.FirstOrDefault(item => item.Id == id)
                        ?? choice.Options.Single(item => item.Id == choice.Default);
                    break;
                case OpticalToggle toggle:
                    toggles[toggle.Key].IsChecked = settings?.Switches?.GetValueOrDefault(toggle.Key, toggle.Initial) ?? toggle.Initial;
                    break;
            }
        }
        var colorId = settings?.Selections.GetValueOrDefault("input-color");
        var encoding = settings?.Selections.GetValueOrDefault("output-color");
        inputSpace.SelectedItem = OpticalControls.InputFor(colorId);
        outputSpace.SelectedItem = OpticalControls.OutputFor(encoding);
        opticsInputSpace.SelectedItem = OpticalControls.InputFor(settings?.Selections.GetValueOrDefault(OpticalControls.OpticsInput) ?? colorId);
        opticsOutputSpace.SelectedItem = OpticalControls.OutputFor(settings?.Selections.GetValueOrDefault(OpticalControls.OpticsOutput) ?? encoding);
        // Compare and hardware quality settings are UI preferences, not part of a look.
        CompareSource = false;
    }

    private FrameworkElement Build()
    {
        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = "Live optical Viewer uses Capture One’s development settings as input to Spektrafilm.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 1),
        });

        AddInputColorChoice(filmColorControls, inputSpace, "input-color", "Input color space");
        AddPreviewChoice(filmColorControls, outputSpace, "output-color", "Render output encoding", OpticalControls.Outputs[0].Label);
        AddToggle(opticsColorControls, OpticalControls.OpticsColorOverride);
        toggles[OpticalControls.OpticsOverride].ToolTip =
            "Automatic requests a verified Linear Rec.2020 development from Capture One. The Viewer and export recipe handle delivery color.";
        AddInputColorChoice(opticsManualColorControls, opticsInputSpace, OpticalControls.OpticsInput, "Optics input color space");
        AddPreviewChoice(opticsManualColorControls, opticsOutputSpace, OpticalControls.OpticsOutput,
            "Optics render output encoding", OpticalControls.Outputs[0].Label);
        opticsColorControls.Children.Add(opticsManualColorControls);
        RefreshOpticsColorControls();
        var color = new StackPanel();
        color.Children.Add(filmColorControls);
        color.Children.Add(opticsColorControls);
        body.Children.Add(Section("optics-color-management", "Color management", color));

        foreach (var toggle in OpticalControls.EffectSwitches)
            AddToggle(EffectControls, toggle);
        foreach (var group in OpticalControls.Sections)
        {
            var view = BuildSection(group);
            opticsSections.Add((group.Key, view));
            body.Children.Add(view);
        }
        choices["film-format"].ToolTip = "Film format sets the physical scale of grain, diffusion and other optical effects.";
        values["enlarger-scale"].ToolTip = "1.0 keeps the original framing. Higher values magnify the image inside the frame.";
        return Section("optics", "Spektrafilm optics", body);
    }

    private FrameworkElement BuildSection(OpticalSection group)
    {
        var panel = new StackPanel();
        if (group.Key == "optics-grain-synthesis")
        {
            fastSynthesis.Checked += (_, _) => OnPreferencesChanged();
            fastSynthesis.Unchecked += (_, _) => OnPreferencesChanged();
            panel.Children.Add(fastSynthesis);
        }
        if (group.Key == "optics-enlarger")
            panel.PreviewMouseWheel += ScrollPastFramingControls;
        foreach (var item in group.Items)
        {
            switch (item)
            {
                case OpticalSlider slider:
                    AddSlider(panel, slider);
                    break;
                case OpticalChoice choice:
                    AddChoice(panel, choice);
                    break;
                case OpticalToggle toggle:
                    AddToggle(panel, toggle);
                    break;
                case OpticalSection section:
                    panel.Children.Add(BuildSection(section));
                    break;
            }
        }
        FrameworkElement view = group.Key is { } key ? Section(key, group.Label, panel) : panel;
        if (group.PrintOnly)
        {
            ToolTipService.SetShowOnDisabled(view, true);
            printOnlyControls.Add(view);
        }
        return view;
    }

    private static Expander Section(string key, string title, UIElement content) =>
        PanelPreferences.CreateSection(key, title, content, 5);

    private void AddToggle(Panel panel, OpticalToggle definition)
    {
        var item = new CheckBox { Content = definition.Label, IsChecked = definition.Initial, Focusable = true, IsTabStop = true,
            Margin = new Thickness(0, 3, 0, 2) };
        AutomationProperties.SetAutomationId(item, definition.Key);
        AutomationProperties.SetName(item, definition.Label);
        AutomationProperties.SetHelpText(item, definition.Initial ? "On by default." : "Off by default.");
        item.Checked += (_, _) => OnOpticalSelectorChanged();
        item.Unchecked += (_, _) => OnOpticalSelectorChanged();
        toggles.Add(definition.Key, item);
        panel.Children.Add(item);
    }

    private static void ScrollPastFramingControls(object sender, MouseWheelEventArgs args)
    {
        // Pass wheel input to the enclosing scroll area before it reaches a slider.
        args.Handled = true;
        ((UIElement)sender).RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
        {
            RoutedEvent = Mouse.MouseWheelEvent,
        });
    }

    private void AddSlider(Panel panel, OpticalSlider definition)
    {
        var control = new NativeSlider(definition.Key, definition.Label, definition.Minimum, definition.Maximum, definition.Initial, definition.Increment);
        TrackSliderDrag(control);
        control.ValueChanged += (_, _) =>
        {
            if (!loading && OpticalControls.NumericDependents.TryGetValue(definition.Key, out var dependents))
                RefreshOpticalAvailability(dependents);
            OnSettingsChanged();
        };
        values.Add(definition.Key, control);
        panel.Children.Add(control);
    }

    private void AddChoice(Panel panel, OpticalChoice definition)
    {
        var chooser = new ComboBox
        {
            DisplayMemberPath = nameof(OpticalOption.Label),
            ItemsSource = definition.Options,
            SelectedItem = definition.Options.Single(option => option.Id == definition.Default),
        };
        AddLabeledChoice(panel, chooser, definition.Key, definition.Label, ((OpticalOption)chooser.SelectedItem).Label);
        chooser.SelectionChanged += (_, _) => OnOpticalSelectorChanged();
        choices.Add(definition.Key, chooser);
    }

    private void AddInputColorChoice(Panel panel, ComboBox chooser, string key, string title)
    {
        AddLabeledChoice(panel, chooser, key, title, OpticalControls.Inputs[0].Label);
        chooser.DropDownOpened += (_, _) =>
        {
            foreach (var profile in OpticalControls.Inputs) ReadInputProfile(profile.Space);
            UpdateInputProfileItems();
        };
        chooser.ItemContainerGenerator.StatusChanged += (_, _) =>
        {
            if (chooser.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated)
                UpdateInputProfileItems();
        };
        chooser.SelectionChanged += ChangeInputProfile;
    }

    private void RefreshOpticsColorControls() => opticsManualColorControls.Visibility =
        OpticalToggleEnabled(OpticalControls.OpticsOverride) ? Visibility.Visible : Visibility.Collapsed;

    private void AddPreviewChoice(Panel panel, ComboBox chooser, string key, string title, string defaultLabel)
    {
        AddLabeledChoice(panel, chooser, key, title, defaultLabel);
        chooser.SelectionChanged += (_, _) => OnSettingsChanged();
    }

    private static void AddLabeledChoice(Panel panel, ComboBox chooser, string key, string title, string defaultLabel)
    {
        var caption = new TextBlock { Text = title, Margin = new Thickness(0, 4, 0, 1) };
        AutomationProperties.SetAutomationId(chooser, key);
        AutomationProperties.SetLabeledBy(chooser, caption);
        AutomationProperties.SetName(chooser, title);
        AutomationProperties.SetHelpText(chooser, $"Default {defaultLabel}.");
        panel.Children.Add(caption);
        panel.Children.Add(chooser);
    }

    private void AddResolutionControls(Panel panel)
    {
        var resolutions = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        resolutions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        resolutions.ColumnDefinitions.Add(new ColumnDefinition());
        AddRow(0, "viewer-resolution", "Viewer resolution", previewSize);
        AddRow(1, "drag-preview-resolution", "Drag preview resolution", dragPreviewSize);
        previewSize.SelectionChanged += (_, _) =>
        {
            if (previewSize.SelectedItem is Choice { Id: "auto" })
                ResetViewportQuality();
            OnPreferencesChanged();
        };
        dragPreviewSize.SelectionChanged += (_, _) =>
        {
            if (DragLongEdge == 0)
                EndSliderDrag();
            renderSession.ResetDraft(keepRenderer: DragLongEdge > 0, keepSourceLevels: DragLongEdge > 0);
            OnPreferencesChanged();
        };
        panel.Children.Add(resolutions);

        void AddRow(int row, string key, string title, ComboBox chooser)
        {
            resolutions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            AutomationProperties.SetAutomationId(chooser, key);
            AutomationProperties.SetLabeledBy(chooser, label);
            AutomationProperties.SetName(chooser, title);
            chooser.Margin = new Thickness(0, 2, 0, 2);
            Grid.SetRow(label, row);
            Grid.SetRow(chooser, row);
            Grid.SetColumn(chooser, 1);
            resolutions.Children.Add(label);
            resolutions.Children.Add(chooser);
        }
    }

    private void OnPreferencesChanged()
    {
        if (loading) return;
        PanelPreferences.Update(p => p with { ViewerSize = ((Choice)previewSize.SelectedItem).Id,
            DragSize = DragLongEdge, DraftSynthesis = fastSynthesis.IsChecked == true });
        RequestRefresh();
    }

    private void OnOpticalSelectorChanged()
    {
        if (loading)
            return;
        RefreshOpticalAvailability();
        RefreshOpticsColorControls();
        UpdateSectionVisibility();
        OnSettingsChanged();
    }

    internal void RefreshDirAvailability() =>
        RefreshOpticalAvailability(OpticalControls.NumericDependents[FilmControls.Dir.Driver]);

    internal void SetSpectralMethod(string? method)
    {
        if (spectralMethod == method) return;
        spectralMethod = method;
        RefreshOpticalAvailability([OpticalControls.Parameters["color-input-compression"]]);
    }

    private void RefreshOpticalAvailability(IEnumerable<OpticalControls.Binding>? affected = null)
    {
        foreach (var binding in affected ?? OpticalControls.ConditionalParameters)
        {
            var key = binding.Parameter.Key;
            FrameworkElement control = binding.Parameter switch
            {
                OpticalSlider => values[key],
                OpticalChoice => choices[key],
                _ => toggles[key],
            };
            var hint = binding.UnavailableReason(printing, OpticalToggleEnabled, SelectedOpticalChoice, ReadNumber);
            control.IsEnabled = hint is null;
            if (control is NativeSlider slider)
                slider.SetAvailabilityHint(hint);
            else
                AutomationProperties.SetItemStatus(control, hint ?? string.Empty);
            control.ToolTip = hint ?? (binding.Parameter is OpticalSlider ? binding.Parameter.Label : null);
            ToolTipService.SetShowOnDisabled(control, true);
        }
    }

    private double ReadNumber(string key) => values.TryGetValue(key, out var slider)
        ? slider.Value : FilmStage.WireNumber(readFilmNumber(key));

    private string SelectedOpticalChoice(string key) => key == FilmControls.SpectralMethodOption ? spectralMethod ?? string.Empty
        : (choices[key].SelectedItem as OpticalOption)?.Id ?? ((OpticalChoice)OpticalControls.Parameters[key].Parameter).Default;

    private bool OpticalToggleEnabled(string key) => toggles[key].IsChecked == true;

    private void OnSettingsChanged()
    {
        if (loading)
            return;
        SettingsChanged?.Invoke();
        RequestRefresh();
    }

    internal void EndFullViewComparison(Guid variant) => viewer.EndFullViewComparison(variant);

    internal void RequestRefresh()
    {
        if (loading || !enabled || disposed)
            return;
        if (dragging)
            lastDragChange = Environment.TickCount64;
        queued = true;
        CancelComparisonPreview();
        InvalidateSettledFrame();
        if (CompareSource)
            viewer.ClearRegion();
        selectionUnavailable = false;
        retryViewer.Visibility = Visibility.Collapsed;
        inputRevision++;
        if (renderSession.WarmingDraft)
            renderSession.PendingDraft?.Cancel();
        if (renderSession.RenderingFinal && !dragging)
            renderSession.Pending?.Cancel();
        refresh.Start();
    }

    private void InvalidateSettledFrame()
    {
        frameCurrent = false;
        histogram.SetFrame(null);
        savePreview.IsEnabled = false;
    }

    internal void TrackSliderDrag(NativeSlider slider)
    {
        slider.DragStarted += (_, _) => BeginSliderDrag();
        slider.DragCompleted += (_, _) => EndSliderDrag();
        slider.LostMouseCapture += (_, _) => EndSliderDrag();
        slider.Unloaded += (_, _) => EndSliderDrag();
        // Keyboard repetition groups native history without entering the
        // pointer's draft-render mode before any value has changed.
        slider.KeyboardAdjustment += active => SliderGestureActivity?.Invoke(active);
    }

    internal void BeginSliderDrag()
    {
        if (renderSession.RenderingFinal) renderSession.Pending?.Cancel();
        if (renderSession.WarmingDraft) renderSession.PendingDraft?.Cancel();
        dragging = true;
        dragGesture++;
        lastDragChange = 0;
        SliderGestureActivity?.Invoke(true);
    }

    internal void EndSliderDrag()
    {
        if (!dragging)
            return;
        dragging = false;
        SliderGestureActivity?.Invoke(false);
        if (lastDragChange != 0)
            RequestRefresh();
    }

    private bool WantsDragPreview => dragging && DragLongEdge > 0 && lastDragChange != 0
        && Environment.TickCount64 - lastDragChange < DragSettleDelay && !CompareSource;

    internal void SetEnabled(bool value)
    {
        if (disposed) return;
        enabled = value;
        retryExport.IsEnabled = value || interruptedExport?.Publication is not null;
        if (enabled)
        {
            RequestRefresh();
        }
        else
        {
            ClearPreview();
        }
    }

    private bool OutputRenderActive => exportActivity.Active is not null || exportActivity.BatchActive || lutRenderActive;

    private void UpdateExportControls()
    {
        var active = exportActivity.Active;
        var message = exportActivity.Message;
        if (exportActivity.ReadIdleRecovery(exportJobs) is { } recovery)
        {
            interruptedBatch = recovery.Batch;
            interruptedExport = recovery.Single;
            message ??= recovery.Batch is null ? DescribePreviousExport(recovery.Latest) : "Interrupted batch · Review pending exports.";
        }
        if (message is not null)
            exportStatus.Text = message;
        cancelExport.Visibility = active is { IsAccepted: true } ? Visibility.Visible : Visibility.Collapsed;
        stopExportBatch.Visibility = exportActivity.BatchActive && !exportActivity.BatchStopped ? Visibility.Visible : Visibility.Collapsed;
        stopExportBatch.Content = active is { IsAccepted: true } ? "Stop after this image" : "Stop batch";
        var busy = active is not null || exportActivity.BatchActive;
        var resume = exportWasActive && !busy;
        exportWasActive = busy;
        if (resume)
            RequestRefresh();
        retryExport.Visibility = !busy && interruptedBatch is null && interruptedExport is not null ? Visibility.Visible : Visibility.Collapsed;
        retryExport.IsEnabled = enabled || interruptedExport?.Publication is not null;
        retryExport.Content = interruptedExport?.Publication is not null ? "Check interrupted export…" : "Retry interrupted export…";
        resumeExportBatch.Visibility = discardExportBatch.Visibility = !busy && interruptedBatch is not null
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private sealed record BatchExport(HostProfile.Target Target, HostImageSource.Snapshot Snapshot, OpticalInput Input,
        string Encoding, double Strength, string[] Arguments, OutputPathGuard.OriginalFile Original, string? RetryModel,
        ExportColorProfile DeliveryProfile,
        OutputPathGuard.ApprovedDestination? Destination = null,
        ExportBatchPlan? Plan = null, ExportBatchEntry? Entry = null);

    private static HashSet<OutputPathGuard.FileIdentity> BatchOriginals(IEnumerable<BatchExport> sources) =>
        sources.Select(source => source.Original.Identity).OfType<OutputPathGuard.FileIdentity>().ToHashSet();

    private OutputPathGuard.ApprovedDestination CheckQueuedDestination(BatchExport batch, ExportBatchPlan plan,
        ExportBatchEntry entry, CancellationToken stop)
    {
        var root = plan.RootFor(entry) ?? throw new InvalidDataException("The saved output has no approved recipe folder.");
        var predecessor = exportJobs.ReadPreviousOutput(plan, entry);
        var destination = batch.Original.ApproveInBatch(entry.Destination, root.Folder, root.Identity);
        if (entry.Overwrite is { } approval)
            destination.VerifyOverwrite(approval, predecessor, stop);
        return destination;
    }

    private async Task<BatchExport> CaptureBatchSourceAsync(HostProfile.Selection item, CancellationToken token,
        IDestinationProcessingSettings? destination = null)
    {
        var target = HostProfile.TargetFor(item.Variant);
        var saved = readBatchLook(target.VariantId);
        var strength = saved.RequiresRender ? saved.Look.Strength : 0;
        var (input, output) = strength == 0
            ? new OpticalColorEncoding(OpticalControls.Inputs[0], OpticalControls.Outputs[0])
            : OpticalControls.ResolveColor(!saved.Enabled, saved.Optics.Selections, saved.Optics.Switches);
        var encoding = output.Id;
        var arguments = strength == 0 ? Array.Empty<string>()
            : LookRendererOptions.Build(saved.RenderLook, input.Id, encoding, export: true, draft: false, saved.Optics, fastSynthesis: false);
        var original = await Task.Run(() => new OutputPathGuard.OriginalFile(target.SourcePath), token).WaitAsync(token);
        token.ThrowIfCancellationRequested();
        var snapshot = HostImageSource.CaptureBatchExport(item, target, input.Space, destination);
        if (snapshot.Recipe is not { } recipe)
            throw new InvalidOperationException("Select an Export Recipe before starting a batch.");
        return new(target, snapshot, input, encoding, strength, arguments, original, snapshot.ReadRetryModel(),
            ExportColorProfile.ForRecipe(recipe.ColorProfileName, recipe.ColorProfilePath));
    }

    private static bool ConfirmExportAction(Button button, string text) =>
        (Window.GetWindow(button) is { IsVisible: true } owner
            ? MessageBox.Show(owner, text, StartupHook.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            : MessageBox.Show(text, StartupHook.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)) == MessageBoxResult.Yes;

    internal async Task<int> ExportBatchAsync(HostProfile.Selection[] selection, Window? owner,
        Func<OpenFolderDialog, Window?, string?> chooseFolder, bool useRecipeDestination)
    {
        if (disposed || OutputRenderActive) return 0;
        if (interruptedBatch is not null)
        {
            exportActivity.Report(null, "Resume or discard the interrupted batch before starting another batch.");
            return 0;
        }
        if (selection.Length < 2)
        {
            exportActivity.Report(null, "Select at least two images for batch export.");
            return 0;
        }

        var saved = 0;
        var skipped = 0;
        var failed = 0;
        var canceled = 0;
        string? firstError = null;
        string? summary = null;
        SpektraExport.RecipeDelivery? completedDelivery = null;
        var token = exportActivity.BeginBatch(lifetime.Token);
        if (owner is not null) owner.Closed += StopBatchPreparationOnDialogClose;
        try
        {
            var recipeCopy = useRecipeDestination ? HostImageSource.CopySelectedRecipe(window)
                ?? throw new InvalidOperationException("Select an Export Recipe before starting the batch.") : null;
            var confirmedRecipe = recipeCopy is null ? null : HostImageSource.ReadSelectedRecipe(window, recipeCopy);
            var counter = confirmedRecipe?.Naming?.AdvanceCounter is not null
                ? new ExportBatchCounter(document.OutputCounter, document.OutputCounterIncrement, confirmedRecipe.Name, confirmedRecipe.Filename)
                : null;
            exportActivity.Report(null, "Preparing batch export…");
            await DrainPreviewWorkersAsync(token);
            await HostImageSource.WaitForNativeDevelopmentAsync(token);
            token.ThrowIfCancellationRequested();
            var sources = new List<BatchExport>();
            foreach (var item in selection)
            {
                try
                {
                    sources.Add(await CaptureBatchSourceAsync(item, token, recipeCopy));
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
                {
                    failed++;
                    firstError ??= error.GetBaseException().Message;
                    StartupHook.Log("Could not prepare a Spektrafilm batch image: " + error.GetBaseException().Message);
                }
            }
            if (sources.Count == 0)
                return saved;
            token.ThrowIfCancellationRequested();

            var batchRecipe = sources[0].Snapshot.Recipe!;
            var recipes = sources.Select(item => item.Snapshot.Recipe!).ToArray();
            if (recipes.Any(recipe => !recipe.MatchesBatchRecipe(confirmedRecipe ?? batchRecipe)))
                throw new InvalidOperationException("The selected Export Recipe changed during preparation. Start the batch again.");
            var names = recipes.Select(recipe => recipe.SuggestedFilename).ToArray();
            if (counter is not null)
            {
                if (sources.Count != selection.Length || !counter.Valid(sources.Count))
                    throw new InvalidOperationException("The Output Counter batch could not prepare every selected photo or fit its counter range.");
                for (var index = 0; index < recipes.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var recipe = recipes[index];
                    // The subfolder manager resolves its own token set. On
                    // Capture One 16.4 it leaves Output Counter as literal text.
                    if (recipe.Naming?.ForecastCounter is not { } forecast
                        || !StringComparer.Ordinal.Equals(forecast(counter.First), recipe.SuggestedFilename)
                        || forecast(counter.At(index)) is not { } numbered
                        || index != 0 && StringComparer.Ordinal.Equals(numbered, recipe.SuggestedFilename))
                        throw new InvalidOperationException("Capture One could not forecast the recipe's Output Counter filenames. Check the naming tokens.");
                    names[index] = numbered;
                }
            }
            var omissions = recipes.Aggregate(SpektraExport.RecipeOmission.None, (flags, recipe) => flags | recipe.Omissions);
            var policy = new SpektraExport.RecipeDelivery(batchRecipe.FormatId, batchRecipe.TiffBits, batchRecipe.CropMode, omissions,
                HasPsdCropPath: recipes.All(recipe => recipe.CropPath is not null),
                HasPsdGuides: recipes.Any(recipe => recipe.Guides is { Length: > 0 }));
            var recipeRoots = confirmedRecipe is null ? null
                : await Task.Run(() => ResolveBatchRecipeRoots(recipes, names, policy, token), token).WaitAsync(token);
            if (counter is not null && recipeRoots is null)
                throw new InvalidOperationException("Choose a supported direct destination for this recipe's Output Counter batch.");
            if (disposed || owner is { IsVisible: false } || exportActivity.BatchStopped)
            {
                summary = "Batch export canceled.";
                return saved;
            }
            var destination = recipeRoots is null ? null : recipeRoots[batchRecipe.Location.Root!].Folder;
            var overwriteRecipe = recipeRoots is not null && batchRecipe.OverwriteExistingOutput;
            if (overwriteRecipe && sources.Count != selection.Length)
                throw new InvalidOperationException("Every selected original must be available before applying recipe Overwrite.");
            var protectedOriginals = overwriteRecipe ? BatchOriginals(sources) : null;
            if (destination is null)
            {
                var skipExisting = policy.CanSkipRecipeOutput && recipes.Any(recipe => recipe.SkipExistingOutput && recipe.SuggestedFilename is not null);
                var picker = new OpenFolderDialog { Title = policy.BatchTitle(sources.Count, skipExisting), Multiselect = false };
                if (batchRecipe.SuggestedDirectory is { } suggested && recipes.All(recipe =>
                    StringComparer.OrdinalIgnoreCase.Equals(suggested, recipe.SuggestedDirectory)))
                    picker.InitialDirectory = suggested;
                destination = chooseFolder(picker, owner);
            }
            if (destination is null || disposed || exportActivity.BatchStopped)
            {
                summary = "Batch export canceled.";
                return saved;
            }
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
            var queue = new List<BatchExport>(sources.Count);
            var entries = new List<ExportBatchEntry>(sources.Count);
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasMultipleRoots = recipeRoots is { Count: > 1 };
            var prepared = 0;
            foreach (var item in sources)
            {
                exportActivity.Report(null, $"Checking batch image {++prepared} of {sources.Count}…");
                token.ThrowIfCancellationRequested();
                try
                {
                    var recipe = item.Snapshot.Recipe!;
                    var stem = names[prepared - 1];
                    var name = SpektraExport.SuggestedOutputName(stem, item.Target.SourcePath, policy.Extension);
                    var recipeRoot = recipeRoots is null ? null : recipeRoots[recipe.Location.Root!];
                    var baseFolder = recipeRoot?.Folder ?? folder;
                    var relative = recipeRoot is null ? null : recipe.Location.RelativeSubfolder;
                    var output = relative is null ? baseFolder : Path.Combine(baseFolder, relative);
                    var requestedPath = Path.Combine(output, name);
                    var allowSkip = policy.CanSkipRecipeOutput && recipe.SkipExistingOutput && stem is not null
                        && (recipeRoot is not null || !reserved.Contains(requestedPath));
                    var allowOverwrite = recipeRoot is not null && recipe.OverwriteExistingOutput;
                    OutputPathGuard.ApprovedDestination Approve(string path) => recipeRoot is null ? item.Original.Approve(path)
                        : item.Original.ApproveInBatch(path, recipeRoot.Folder, recipeRoot.Identity);
                    var approved = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (allowSkip && ExistingRecipeOutput(requestedPath, Approve) is { } existing)
                            return existing;
                        item.DeliveryProfile.VerifyFiles();
                        if (relative is not null)
                            OutputPathGuard.PrepareRecipeSubfolder(baseFolder, recipeRoot!.Identity, relative, token);
                        if (recipeRoot is null || recipe.AddSuffixToExistingFileName)
                            return ApproveNewBatchDestination(output, name, Approve, reserved, token,
                                nativeSuffix: recipeRoot is not null);
                        var exact = Approve(requestedPath);
                        if (allowOverwrite || allowSkip)
                            return exact;
                        if (exact.AlreadyExists || reserved.Contains(exact.Path))
                            throw new IOException("A file now occupies a recipe output name. Start Export again to choose how to proceed.");
                        return exact;
                    }, token).WaitAsync(token);
                    var skip = approved.AlreadyExists && allowSkip;
                    // Capture One decides Skip at batch approval. Another
                    // admitted job can occupy this initially empty filename.
                    var skipApprovedEmpty = recipeRoot is not null && allowSkip && !skip && reserved.Contains(approved.Path);
                    var overwrite = allowOverwrite || skipApprovedEmpty ? approved.CaptureOverwrite(protectedOriginals) : null;
                    var descriptor = skip ? null : await CaptureBatchDescriptorAsync(item, token).WaitAsync(token);
                    if ((counter is not null || overwrite is not null) && !skip && descriptor is null)
                        throw new InvalidOperationException("A batch image could not be verified before approving its recipe output.");
                    if (!skip) reserved.Add(approved.Path);
                    queue.Add(item with { Destination = approved });
                    entries.Add(new(Guid.NewGuid(), item.Target.ImageId, item.Target.VariantId, item.Target.SourcePath,
                        approved.Path, descriptor, SkipExisting: skip, RecipeRoot: hasMultipleRoots ? recipeRoot : null,
                        Overwrite: overwrite, SkipApprovedEmpty: skipApprovedEmpty));
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
                {
                    failed++;
                    firstError ??= error.GetBaseException().Message;
                }
            }
            if (queue.Count == 0)
                return saved;
            if (counter is not null && queue.Count != sources.Count)
                throw new InvalidOperationException("The Output Counter batch could not approve every filename. " + firstError);
            if (overwriteRecipe && queue.Count != sources.Count)
                throw new InvalidOperationException("The Overwrite batch could not approve every filename. " + firstError);
            token.ThrowIfCancellationRequested();
            if (disposed || owner is { IsVisible: false } || exportActivity.BatchStopped)
            {
                summary = "Batch export canceled.";
                return saved;
            }
            var sharedRoot = hasMultipleRoots || recipeRoots is null ? null : recipeRoots.Values.Single().Identity;
            var plan = ExportBatchPlan.Create(folder, entries.ToArray(), sharedRoot, counter);
            if (owner is not null) owner.Closed -= StopBatchPreparationOnDialogClose;
            exportJobs.SaveBatch(plan, token);
            interruptedBatch = plan;
            plan = ReserveBatchCounter(plan, token, resuming: false);
            exportActivity.PersistBatchStop = () => CloseBatchPlan(plan);
            for (var index = 0; index < queue.Count; index++)
            {
                if (exportActivity.BatchStopped)
                {
                    canceled += queue.Count - index;
                    break;
                }
                var entry = plan.Entries[index];
                if (entry.SkipExisting)
                {
                    RecordBatchSkip(plan, entry);
                    skipped++;
                    continue;
                }
                var item = queue[index] with { Plan = plan, Entry = entry };
                exportActivity.Report(null, $"Exporting image {index + 1} of {queue.Count}…");
                var success = await RunExportWithDestinationAsync(true, null, ChooseExportDestination, null, item);
                if (success)
                {
                    saved++;
                    completedDelivery = policy with
                    {
                        Omissions = (completedDelivery?.Omissions ?? SpektraExport.RecipeOmission.None) | item.Snapshot.Recipe!.Omissions,
                        HasPsdCropPath = (completedDelivery?.HasPsdCropPath ?? true) && item.Snapshot.Recipe!.CropPath is not null,
                        HasPsdGuides = (completedDelivery?.HasPsdGuides ?? false) || item.Snapshot.Recipe!.Guides is { Length: > 0 },
                    };
                    continue;
                }
                var latest = exportJobs.ReadBatchItem(plan, entry);
                if (latest?.Stage == ExportStage.Canceled || latest is null && exportActivity.BatchStopped)
                {
                    canceled++;
                    continue;
                }
                failed++;
                firstError ??= exportActivity.Message;
            }
            if (plan.Entries.All(item => exportJobs.ReadBatchItem(plan, item) is { Finished: true }))
                CloseBatchPlan(plan);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            summary = "Batch export canceled.";
        }
        catch (Exception error)
        {
            summary = "Could not start the batch export. " + error.GetBaseException().Message;
            StartupHook.Log(error.ToString());
        }
        finally
        {
            if (owner is not null) owner.Closed -= StopBatchPreparationOnDialogClose;
            var deliveryNote = completedDelivery is { } completed
                ? completed.SavedNote(SpektraExport.FormatFor(completed.Extension), batch: true) : null;
            var details = string.Join(Environment.NewLine, new[] { firstError, deliveryNote }.OfType<string>());
            var outcome = $"Saved {saved} of {selection.Length} images · {failed} failed · {canceled} canceled"
                + (skipped > 0 ? $" · {skipped} skipped" : "");
            exportActivity.EndBatch(summary ?? (details.Length == 0 ? outcome : outcome + Environment.NewLine + details));
        }
        // The native confirmation is complete even when every output was skipped.
        return useRecipeDestination ? saved + skipped : saved;
    }

    private void StopBatchPreparationOnDialogClose(object? sender, EventArgs args) => exportActivity.StopBatch(persist: false);

    private void RecordBatchSkip(ExportBatchPlan plan, ExportBatchEntry entry)
    {
        var receipt = exportJobs.Report(exportJobs.BeginBatchItem(plan, entry), ExportStage.Skipped);
        StartupHook.Log("export.recipe-skip.v1", new { JobId = receipt.JobId });
    }

    private Task<ExportRetryDescriptor?> CaptureBatchDescriptorAsync(BatchExport item, CancellationToken token,
        FileStream? held = null, string? originalSha256 = null, ReadOnlyMemory<byte> runtimeDigests = default)
    {
        return CaptureRetryDescriptorAsync(item.Snapshot, item.RetryModel, item.Original, item.Arguments, item.Strength, item.Encoding,
            item.DeliveryProfile, followRecipe: true, token, held, originalSha256, runtimeDigests);
    }

    private static async Task<ExportRuntimeFingerprint> CaptureBatchRuntimeAsync(CancellationToken token)
    {
        var root = Environment.GetEnvironmentVariable("SPEKTRAFILM_ROOT")
            ?? throw new IOException("The Spektrafilm renderer folder is unavailable.");
        var runtime = await Task.Run(() => ExportRuntimeFingerprint.CaptureAsync(root, RuntimeAssets.RequiredFiles, token), token);
        StartupHook.Log("export.recipe-runtime-fingerprint.v1", new { Bytes = runtime.BytesHashed, Files = RuntimeAssets.RequiredFiles.Count });
        return runtime;
    }

    private bool CloseBatchPlan(ExportBatchPlan plan, bool discardPending = false)
    {
        try
        {
            if (discardPending)
            {
                if (!exportJobs.DiscardPendingBatch(plan.Id))
                {
                    exportActivity.Report(null, "The pending batch changed. Review the current export status.");
                    return false;
                }
            }
            else exportJobs.SaveBatch(plan with { Closed = true });
            interruptedBatch = null;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            StartupHook.Log("Could not close the saved export batch: " + error.GetBaseException().Message);
            if (!OutputRenderActive)
                exportActivity.Report(null, "Could not close the saved batch. Check access to the Spektrafilm data folder.");
            return false;
        }
    }

    private async Task<int> ResumeExportBatchAsync(Func<string, bool> confirm)
    {
        if (disposed || OutputRenderActive || interruptedBatch is not { } plan) return 0;
        var saved = 0;
        var occupied = 0;
        var alreadySaved = 0;
        var pending = plan.Entries.Length;
        var approvedRecovery = false;
        ExportRuntimeFingerprint? runtime = null;
        string? detail = null;
        var token = exportActivity.BeginBatch(lifetime.Token);
        try
        {
            var message = plan.Entries.Any(entry => entry.RecipeRoot is not null)
                ? "Resume pending exports in their original recipe folders?"
                : $"Resume pending exports in {plan.Folder}?";
            message += plan.Version == 6
                ? " Approved collision policies can replace an earlier output from this batch. Overwrite can also replace an approved existing file. Files that changed independently are preserved."
                : " Existing files are preserved.";
            (int Value, int Increment)? approvedCounter = null;
            if (plan.Counter is { } counter)
            {
                var live = (Value: document.OutputCounter, Increment: document.OutputCounterIncrement);
                var next = counter.At(plan.CounterSlots);
                if (live.Value < next)
                {
                    approvedCounter = live;
                    message += Environment.NewLine + Environment.NewLine
                        + $"Capture One’s Output Counter will move from {live.Value} to {next}. "
                        + $"Its current increment of {live.Increment} will stay in use.";
                }
            }
            if (!confirm(message) || disposed || exportActivity.BatchStopped) return 0;
            approvedRecovery = true;
            exportActivity.PersistBatchStop = () => CloseBatchPlan(plan);
            await DrainPreviewWorkersAsync(token);
            await HostImageSource.WaitForNativeDevelopmentAsync(token);
            token.ThrowIfCancellationRequested();
            plan = ReserveBatchCounter(plan, token, resuming: true, approvedCounter);
            foreach (var entry in plan.Entries)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var previous = exportJobs.ReadBatchItem(plan, entry);
                    if (previous is { Finished: true }) continue;
                    var approvedRoot = plan.RootFor(entry);
                    if (entry.SkipExisting)
                    {
                        RecordBatchSkip(plan, entry);
                        occupied++;
                        continue;
                    }
                    if (previous is { Publication: not null })
                    {
                        if (approvedRoot is not null)
                            await Task.Run(() => OutputPathGuard.VerifyBatchFolder(Path.GetDirectoryName(entry.Destination)!,
                                approvedRoot.Folder, approvedRoot.Identity), token).WaitAsync(token);
                        if (await CompletePublishedAsync(previous, token) is not null)
                        {
                            alreadySaved++;
                            continue;
                        }
                    }
                    var recipe = entry.RecipeName is { } name ? HostImageSource.FindEnabledRecipe(window, name)
                        ?? throw new InvalidOperationException($"Enable the saved Export Recipe '{name}' to resume this file.") : null;
                    var source = await CaptureBatchSourceAsync(HostProfile.RecoverSelection(window, document, entry), token, recipe);
                    if (entry.SkipApprovedEmpty && source.Snapshot.Recipe is not { SkipExistingOutput: true })
                        throw new InvalidOperationException("Restore the recipe’s Skip setting before resuming this file.");
                    if (!entry.SkipApprovedEmpty && entry.Overwrite is not null
                        && source.Snapshot.Recipe is not { OverwriteExistingOutput: true })
                        throw new InvalidOperationException("Restore the recipe’s Overwrite setting before resuming this file.");
                    var approved = await Task.Run(() => approvedRoot is not null
                        ? source.Original.ApproveInBatch(entry.Destination, approvedRoot.Folder, approvedRoot.Identity)
                        : source.Original.Approve(entry.Destination), token).WaitAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (approved.AlreadyExists && entry.Overwrite is null)
                    {
                        RecordBatchSkip(plan, entry);
                        occupied++;
                        continue;
                    }
                    if (entry.Retry is null)
                        throw new InvalidOperationException("A pending image could not be verified at approval.");
                    await using var held = await OpenBatchOriginalAsync(source.Original, token);
                    if (source.Strength > 0 && source.RetryModel is not null)
                        runtime ??= await CaptureBatchRuntimeAsync(token);
                    var descriptor = await CaptureBatchDescriptorAsync(source, token, held, runtimeDigests: runtime?.Digests ?? default);
                    if (entry.Retry.Mismatch(descriptor) is { } mismatch)
                    {
                        StartupHook.Log("export.batch.retry-mismatch.v1", new
                        {
                            Verified = descriptor is not null,
                            SourceChanged = descriptor is not null && descriptor.Original != entry.Retry.Original,
                            NativeModelChanged = descriptor is not null && descriptor.NativeModel != entry.Retry.NativeModel,
                            DeliveryChanged = descriptor is not null && descriptor.Delivery != entry.Retry.Delivery,
                        });
                        throw new InvalidOperationException(mismatch);
                    }
                    if (exportActivity.BatchStopped) break;
                    token.ThrowIfCancellationRequested();
                    if (await RunExportWithDestinationAsync(true, null, ChooseExportDestination, null,
                        source with { Destination = approved, Plan = plan, Entry = entry }, approvedRuntime: runtime))
                        saved++;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
                {
                    detail ??= error.GetBaseException().Message;
                    StartupHook.Log("A saved batch entry could not resume: " + error.GetBaseException().Message);
                }
            }
            pending = plan.Entries.Count(item => exportJobs.ReadBatchItem(plan, item) is not { Finished: true });
            if (pending == 0) CloseBatchPlan(plan);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            pending = plan.Entries.Count(item => exportJobs.ReadBatchItem(plan, item) is not { Finished: true });
            detail = exportActivity.BatchStopped ? "Batch stopped." : "Batch canceled.";
        }
        catch (Exception error)
        {
            detail = error.GetBaseException().Message;
            StartupHook.Log(error.ToString());
        }
        finally
        {
            runtime?.Dispose();
            var summary = approvedRecovery ? $"Resumed batch · {saved} saved"
                + (alreadySaved > 0 ? $" · {alreadySaved} already saved" : "")
                + $" · {occupied} skipped · {pending} pending"
                : "Interrupted batch · Review pending exports.";
            exportActivity.EndBatch(detail is null ? summary : summary + Environment.NewLine + detail);
        }
        return saved;
    }

    private ExportBatchPlan ReserveBatchCounter(ExportBatchPlan plan, CancellationToken stop, bool resuming,
        (int Value, int Increment)? approvedRecovery = null)
    {
        if (plan.Counter is not { } counter)
            return plan;
        stop.ThrowIfCancellationRequested();
        var next = counter.At(plan.CounterSlots);
        var current = (document.OutputCounter, document.OutputCounterIncrement);
        switch (counter.Action(current.OutputCounter, current.OutputCounterIncrement, plan.CounterSlots, resuming, approvedRecovery))
        {
            case ExportCounterAction.Reject:
                throw new InvalidOperationException("Capture One's Output Counter changed after approval. Resume again to review the current counter.");
            case ExportCounterAction.Reserve:
                var recipeMatches = plan.IsRecipeSet
                    ? HostImageSource.FindEnabledRecipeFilename(window, counter.Recipe) == counter.Template
                    : HostImageSource.ActiveRecipe(window) is { } recipe && recipe.Name == counter.Recipe && recipe.Filename == counter.Template;
                if (!recipeMatches
                    || current != (document.OutputCounter, document.OutputCounterIncrement))
                    throw new InvalidOperationException("Capture One's recipe or Output Counter changed. Check the active recipe before resuming or discard the saved batch.");
                // The accepted paths were durably saved before this absolute
                // update. A restart can recognize the same reserved range.
                document.OutputCounter = next;
                if (document.OutputCounter != next)
                    throw new InvalidOperationException("Capture One did not accept the Output Counter reservation.");
                break;
        }
        if (counter.Reserved)
            return plan;
        var reserved = plan with { Counter = counter with { Reserved = true } };
        exportJobs.SaveBatch(reserved, stop);
        interruptedBatch = reserved;
        return reserved;
    }

    private static bool RequiresLargeDocument(HostImageSource.RecipeInfo recipe) =>
        recipe.FormatId == "Psd" && !PsdExport.FitsRecipe(recipe.Width, recipe.Height,
            OverlayPixels(recipe.Watermark) + OverlayPixels(recipe.TransparencyOverlay) + OverlayPixels(recipe.Annotations),
            Encoding.UTF8.GetByteCount(recipe.Metadata.CreateXmp(recipe.Width, recipe.Height)));

    private static long OverlayPixels(ExportOverlay? overlay) => overlay is null ? 0 : (long)overlay.Width * overlay.Height;

    private static Dictionary<string, ExportBatchRoot>? ResolveBatchRecipeRoots(HostImageSource.RecipeInfo[] recipes,
        string?[] names, SpektraExport.RecipeDelivery policy, CancellationToken stop)
    {
        if (!policy.CanWriteRecipeDestination || recipes.Any(recipe => recipe.Location.Root is null
                || (!string.IsNullOrWhiteSpace(recipe.Subfolder) && recipe.Location.RelativeSubfolder is null)
                || RequiresLargeDocument(recipe)) || names.Any(string.IsNullOrWhiteSpace))
            return null;

        if (!recipes[0].AddSuffixToExistingFileName && !recipes[0].OverwriteExistingOutput && !recipes[0].SkipExistingOutput)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < recipes.Length; index++)
            {
                stop.ThrowIfCancellationRequested();
                var recipe = recipes[index];
                var path = Path.Combine(recipe.Location.Root!, recipe.Location.RelativeSubfolder ?? "",
                    names[index]! + policy.Extension);
                if (!paths.Add(path) || File.Exists(path) || Directory.Exists(path))
                    return null;
            }
        }
        var roots = recipes.Select(recipe => recipe.Location).DistinctBy(location => location.Root, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(location => location.Root!, location => new ExportBatchRoot(location.Root!,
                OutputPathGuard.PrepareRecipeRoot(location.Root!, location.CreateRoot, stop)), StringComparer.OrdinalIgnoreCase);
        // Keep collision decisions on one path per physical folder when the batch fans out.
        if (roots.Count > 1 && roots.Values.Any(root => root.Identity.FileId is null
            || !OutputPathGuard.IsDirectDirectory(root.Folder, root.Identity)))
            return null;
        return roots;
    }

    private static OutputPathGuard.ApprovedDestination ApproveNewBatchDestination(string folder, string filename,
        Func<string, OutputPathGuard.ApprovedDestination> approve,
        IReadOnlySet<string> reserved, CancellationToken token, bool nativeSuffix)
    {
        var stem = Path.GetFileNameWithoutExtension(filename);
        var extension = Path.GetExtension(filename);
        var separator = nativeSuffix ? " " : "-";
        for (var suffix = 0; suffix <= 10_000; suffix++)
        {
            token.ThrowIfCancellationRequested();
            var name = suffix == 0 ? filename : stem + separator + suffix.ToString(CultureInfo.InvariantCulture) + extension;
            var path = Path.Combine(folder, name);
            if (reserved.Contains(path) || File.Exists(path) || Directory.Exists(path)) continue;
            var approved = approve(path);
            if (approved.AlreadyExists) continue;
            return approved;
        }
        throw new IOException("There are too many files with the same export name in this folder.");
    }

    private static async Task<FileStream> OpenBatchOriginalAsync(OutputPathGuard.OriginalFile original, CancellationToken token)
    {
        var open = Task.Run(original.OpenRead, token);
        try { return await open.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Windows can still return a file handle after the pending open was abandoned.
            _ = ReleaseWhenOpenedAsync(open);
            throw;
        }

        static async Task ReleaseWhenOpenedAsync(Task<FileStream> open)
        {
            try { await using var stream = await open.ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                // No handle was obtained.
            }
        }
    }

    internal async Task<string> RenderLutAsync(NativeLutExporter.Plan plan, int resolution, double strength, CancellationToken stop)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (OutputRenderActive)
            throw new InvalidOperationException("Wait for the current Spektrafilm export to finish.");
        lutRenderActive = true;
        try
        {
            await DrainPreviewWorkersAsync(stop);
            return await NativeLutExporter.ExportAsync(plan, resolution, strength, stop);
        }
        finally
        {
            lutRenderActive = false;
            RequestRefresh();
        }
    }

    internal Task<bool> ExportAsync(Window? owner) =>
        RunExportWithDestinationAsync(true, owner, ChooseExportDestination, null, useRecipeDestination: true);

    private Task<bool> ExportWithDestinationAsync(bool useRecipeSize, Window? owner,
        Func<SaveFileDialog, Window?, string?> chooseDestination) =>
        RunExportWithDestinationAsync(useRecipeSize, owner, chooseDestination, null);

    private Task<ExportReceipt?> CompletePublishedAsync(ExportReceipt receipt, CancellationToken stop,
        Func<ExportSingleCounter, bool>? reconcileCounter = null) =>
        Task.Run(() => exportJobs.CompletePublished(receipt, stop, reconcileCounter), stop).WaitAsync(stop);

    private Task<bool> RetryInterruptedExportAsync(Func<SaveFileDialog, Window?, string?> chooseDestination) =>
        RecoverInterruptedExportAsync(chooseDestination, message => ConfirmExportAction(retryExport, message));

    private async Task<bool> RecoverInterruptedExportAsync(Func<SaveFileDialog, Window?, string?> chooseDestination,
        Func<string, bool> confirmCounter)
    {
        if (disposed || OutputRenderActive || interruptedExport is not { } interrupted) return false;
        if (interrupted.Publication is not null)
        {
            using var check = new ExportOperation(interrupted.VariantId);
            exportActivity.Begin(check);
            try
            {
                exportActivity.Report(check, "Checking the interrupted export’s output file…");
                var stop = lifetime.Token;
                var dispatcher = retryExport.Dispatcher;
                if (await CompletePublishedAsync(interrupted, stop, counter =>
                    dispatcher.Invoke(() => ReconcileSingleCounter(counter, confirmCounter, stop),
                        System.Windows.Threading.DispatcherPriority.Normal, stop)) is { } completed)
                {
                    interruptedExport = null;
                    exportActivity.Report(check, DescribePreviousExport(completed));
                    return true;
                }
            }
            catch (OperationCanceledException)
            {
                exportActivity.Report(check, DescribePreviousExport(interrupted));
                return false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException)
            {
                exportActivity.Report(check, "Could not confirm the export’s output file. " + error.GetBaseException().Message);
                return false;
            }
            finally { exportActivity.End(check); }
        }
        if (interrupted.Retry is not { } retry)
        {
            exportActivity.Report(null, "Could not confirm the export’s output file. Start a new export.");
            return false;
        }
        if (!enabled)
        {
            exportActivity.Report(null, "Enable Spektrafilm to retry the interrupted render.");
            return false;
        }
        return await RunExportWithDestinationAsync(retry.FollowRecipe, Window.GetWindow(retryExport), chooseDestination, interrupted);
    }

    private bool ReconcileSingleCounter(ExportSingleCounter counter, Func<string, bool> confirm, CancellationToken stop)
    {
        VerifyDocument();
        var current = ReadCounter();
        var next = counter.Next;
        if (current.Value >= next)
            return true;
        VerifyRecipe();
        if (current.Value < 0 || current.Increment <= 0)
            throw new InvalidOperationException("Capture One’s Output Counter has an invalid value.");
        if (!confirm($"The numbered export is already saved. Move Capture One’s Output Counter from {current.Value} to {next}? "
            + $"Its current increment of {current.Increment} will stay in use."))
            return false;
        VerifyDocument();
        if (ReadCounter() != current)
            throw new InvalidOperationException("Capture One’s Output Counter changed while you were confirming. Check the interrupted export again.");
        VerifyRecipe();
        document.OutputCounter = next;
        if (document.OutputCounter != next)
            throw new InvalidOperationException("Capture One did not accept the Output Counter update.");
        return true;

        (int Value, int Increment) ReadCounter() => (document.OutputCounter, document.OutputCounterIncrement);

        void VerifyDocument()
        {
            stop.ThrowIfCancellationRequested();
            if (disposed || document.UUID != counter.Document || !ReferenceEquals(HostProfile.ReadSelection(window).Document, document))
                throw new InvalidOperationException("Open the original Capture One catalog to check this numbered export.");
        }

        void VerifyRecipe()
        {
            if (HostImageSource.FindEnabledRecipeFilename(window, counter.Recipe) != counter.Template)
                throw new InvalidOperationException("Enable the original recipe and restore its naming template to check the interrupted export.");
        }
    }

    private async Task<bool> RunExportWithDestinationAsync(bool useRecipeSize, Window? owner,
        Func<SaveFileDialog, Window?, string?> chooseDestination, ExportReceipt? interrupted, BatchExport? batch = null,
        bool useRecipeDestination = false, RecipeRenderReuse? sharedRecipeRender = null,
        ExportRuntimeFingerprint? approvedRuntime = null)
    {
        if (exportActivity.Active is not null || (batch is null && (disposed || !enabled || exportActivity.BatchActive)))
            return false;
        if (lutRenderActive)
        {
            exportStatus.Text = "Wait for the Spektrafilm LUT export to finish.";
            return false;
        }
        ExportReceipt? receipt = null;
        var outputPublished = false;
        var form = (System.Windows.Forms.Form)window;
        System.Windows.Forms.FormClosedEventHandler? closed = null;
        try
        {
            var look = batch is null ? getSettings() ?? throw new InvalidOperationException("Wait for the Spektrafilm controls to finish loading.") : null;
            var strength = batch?.Strength ?? look!.Strength;
            var target = batch?.Target ?? HostProfile.CaptureTarget(window);
            if (interrupted is not null && interrupted.VariantId != target.VariantId)
                throw new InvalidOperationException("Select the image from the interrupted export and try again.");
            var color = strength == 0 && opticsOnly
                ? new OpticalColorEncoding(OpticalControls.Inputs[0], OpticalControls.Outputs[0])
                : CurrentColor();
            var input = batch?.Input ?? color.Input;
            var encoding = batch?.Encoding ?? color.Output.Id;
            var args = batch?.Arguments ?? (strength > 0 ? RendererOptions(look!, input.Id, encoding, export: true) : Array.Empty<string>());
            // Reserve the export before yielding so the Viewer cannot start another
            // development while Capture One settles the source for the Save request.
            var work = exportWork = new ExportOperation(target.VariantId);
            exportActivity.Begin(work);
            closed = (_, _) => work.Cancel();
            form.FormClosed += closed;
            return await RunExportAsync();

            async Task<bool> RunExportAsync()
            {
                // Capture the native recipe and source at confirmation, before
                // yielding to the Viewer drain or the filesystem.
                var acceptedSnapshot = useRecipeDestination
                    ? HostImageSource.CaptureForExport(window, target, input.Space, captureRecipe: true) : null;
                var drainStarted = Stopwatch.GetTimestamp();
                await DrainPreviewWorkersAsync(work.Token);
                await HostImageSource.WaitForNativeDevelopmentAsync(work.Token);
                work.Token.ThrowIfCancellationRequested();
                if (batch is null && (disposed || owner is { IsVisible: false }))
                    return false;
                var viewerDrainMs = Stopwatch.GetElapsedTime(drainStarted).TotalMilliseconds;
                var original = batch?.Original ?? await Task.Run(() => new OutputPathGuard.OriginalFile(target.SourcePath), work.Token);
                work.Token.ThrowIfCancellationRequested();
                if (batch is null && (disposed || owner is { IsVisible: false }))
                    return false;
                var snapshot = batch?.Snapshot ?? acceptedSnapshot ?? HostImageSource.CaptureForExport(window, target,
                    input.Space, captureRecipe: useRecipeSize);
                var recipe = snapshot.Recipe;
                var deliveryProfile = batch?.DeliveryProfile ?? ExportColorProfile.ForRecipe(recipe?.ColorProfileName, recipe?.ColorProfilePath);
                await using var heldSource = interrupted is null ? null : await Task.Run(original.OpenRead, work.Token);
                ExportRetryDescriptor? retry = null;
                string? verifiedNativeModel = null;
                if (interrupted is not null)
                {
                    exportActivity.Report(work, "Checking the interrupted export…");
                    verifiedNativeModel = snapshot.ReadRetryModel();
                    retry = await CaptureRetryDescriptorAsync(snapshot, verifiedNativeModel, original, args, strength, encoding,
                        deliveryProfile, useRecipeSize, work.Token, heldSource);
                    var expected = interrupted.Retry!;
                    if (retry is null)
                        throw new InvalidOperationException("Spektrafilm could not verify the interrupted export. Start a new export.");
                    if (retry.Original != expected.Original)
                        throw new InvalidOperationException("The original image contents changed. Restore the original or start a new export.");
                    if (retry != expected)
                    {
                        StartupHook.Log("export.retry.settings-changed.v1", new
                        {
                            NativeModelChanged = retry.NativeModel != expected.NativeModel,
                            DeliveryChanged = retry.Delivery != expected.Delivery || retry.FollowRecipe != expected.FollowRecipe,
                        });
                        throw new InvalidOperationException("Capture One settings, the Spektrafilm look or the Export Recipe changed. Restore them or start a new export.");
                    }
                }
                work.Token.ThrowIfCancellationRequested();
                var delivery = new SpektraExport.RecipeDelivery(recipe?.FormatId, recipe?.TiffBits ?? 0, recipe?.CropMode,
                    recipe?.Omissions ?? SpektraExport.RecipeOmission.None, HasPsdCropPath: recipe?.CropPath is not null,
                    HasPsdGuides: recipe?.Guides is { Length: > 0 });
                var extension = interrupted is null ? delivery.Extension : Path.GetExtension(interrupted.Destination);
                var suggestedFormat = SpektraExport.FormatFor(extension);
                var dpi = recipe is null ? ExportResolution.DefaultDpi : ExportResolution.DotsPerInch(recipe.Resolution, recipe.ResolutionUnit);
                var offerLargeDocument = useRecipeDestination && recipe is not null && RequiresLargeDocument(recipe);
                var writeRecipeDestination = useRecipeDestination && delivery.CanWriteRecipeDestination && !offerLargeDocument
                    && recipe?.SuggestedFilename is not null;
                var recipeDirectory = recipe?.ExactDirectory;
                var recipeRoot = recipe?.Location.Root;
                OutputPathGuard.DirectoryIdentity? recipeRootIdentity = null;
                if (writeRecipeDestination && recipeDirectory is null && recipeRoot is not null
                    && (recipe!.Location.CreateRoot || recipe.Location.RelativeSubfolder is not null))
                {
                    var location = recipe.Location;
                    recipeRootIdentity = await Task.Run(() =>
                    {
                        deliveryProfile.VerifyFiles();
                        var identity = OutputPathGuard.PrepareRecipeRoot(recipeRoot, location.CreateRoot, work.Token);
                        if (location.RelativeSubfolder is { } relative)
                            OutputPathGuard.PrepareRecipeSubfolder(recipeRoot, identity, relative, work.Token);
                        return identity;
                    }, work.Token);
                    work.Token.ThrowIfCancellationRequested();
                    if (disposed || owner is { IsVisible: false }) return false;
                    recipeDirectory = Path.Combine(recipeRoot, location.RelativeSubfolder ?? "");
                }
                var suggestedDirectory = recipeDirectory ?? recipe?.SuggestedDirectory;
                var suggestedName = SpektraExport.SuggestedOutputName(recipe?.SuggestedFilename, target.SourcePath, extension,
                    suggestedDirectory, recipe?.AddSuffixToExistingFileName == true);
                var skipPath = batch is null && interrupted is null && delivery.CanSkipRecipeOutput && recipe is { SkipExistingOutput: true,
                    SuggestedFilename: { } stem } && recipeDirectory is not null
                    ? Path.Combine(recipeDirectory, stem + extension) : null;

                if (skipPath is not null && ExistingRecipeOutput(skipPath, ApproveRecipePath) is { } existing)
                    return Skip(existing);

                var approved = batch is { Plan: { } queuedPlan, Entry: { Overwrite: not null } queuedEntry }
                    ? await Task.Run(() => CheckQueuedDestination(batch, queuedPlan, queuedEntry, work.Token), work.Token).WaitAsync(work.Token)
                    : batch?.Destination;
                if (writeRecipeDestination && recipeDirectory is not null)
                {
                    var proposed = ApproveRecipePath(Path.Combine(recipeDirectory, suggestedName));
                    if (!proposed.AlreadyExists || recipe is { OverwriteExistingOutput: true } && proposed.IsDirectExistingFile)
                        approved = proposed;
                    else if (StringComparer.OrdinalIgnoreCase.Equals(skipPath, proposed.Path))
                        return Skip(proposed);
                }
                if (approved is null)
                {
                    var picker = new SaveFileDialog
                    {
                        Title = (offerLargeDocument ? "Choose PSB for a large Photoshop document · " : "")
                            + delivery.SaveTitle(recipe?.Width ?? 0, recipe?.Height ?? 0, deliveryProfile.Label),
                        Filter = interrupted is null ? SpektraExport.FileFilter : SpektraExport.FilterFor(suggestedFormat),
                        FilterIndex = interrupted is null ? (int)suggestedFormat + 1 : 1,
                        FileName = interrupted is null ? suggestedName : Path.GetFileName(interrupted.Destination),
                        DefaultExt = extension,
                        AddExtension = true,
                        OverwritePrompt = true,
                        InitialDirectory = interrupted is null ? suggestedDirectory ?? ""
                            : Path.GetDirectoryName(interrupted.Destination) ?? "",
                    };
                    var destination = chooseDestination(picker, owner);
                    work.Token.ThrowIfCancellationRequested();
                    if (destination is null)
                    {
                        if (interrupted is not null)
                            exportActivity.Report(work, DescribePreviousExport(interrupted));
                        return false;
                    }
                    approved = original.Approve(destination);
                }

                OutputPathGuard.ApprovedDestination ApproveRecipePath(string path) => recipeRootIdentity is { } identity
                    ? original.ApproveInBatch(path, recipeRoot!, identity) : original.Approve(path);

                work.Token.ThrowIfCancellationRequested();
                var outputContainer = SpektraExport.FormatFor(approved.Path);
                if (interrupted is not null && suggestedFormat != outputContainer)
                    throw new InvalidOperationException("Use the original file format when retrying an interrupted export.");
                if (approved.AlreadyExists && StringComparer.OrdinalIgnoreCase.Equals(skipPath, approved.Path))
                    return Skip(approved);
                if (batch is null)
                {
                    if (verifiedNativeModel is not null)
                        snapshot.VerifyRetryModel(verifiedNativeModel);
                    deliveryProfile.Prepare();
                }
                var outputFormat = SpektraExport.PixelFormatFor(outputContainer);
                var deliveryNote = delivery.SavedNote(outputContainer);
                var numbered = batch is null && StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(suggestedName),
                    Path.GetFileNameWithoutExtension(approved.Path)) ? recipe?.Naming : null;
                receipt = batch is { Plan: { } plan, Entry: { } entry }
                    ? exportJobs.BeginBatchItem(plan, entry)
                    : exportJobs.AcceptRetry(work.VariantId, approved.Path, interrupted?.JobId);
                work.IsAccepted = true;
                interruptedExport = null;
                exportActivity.Report(work, "Preparing the accepted export…");
                if (owner is { IsVisible: true } && owner.Title.EndsWith(ExportFailureTitleSuffix, StringComparison.Ordinal))
                    owner.Title = owner.Title[..^ExportFailureTitleSuffix.Length];
                var jobId = receipt.JobId;
                var started = Stopwatch.GetTimestamp();
                if (batch is not null)
                    deliveryProfile.Prepare();
                await using var exportSource = heldSource is null ? await Task.Run(original.OpenRead, work.Token) : null;
                if (batch is null)
                {
                    retry ??= await CaptureRetryDescriptorAsync(snapshot, snapshot.ReadRetryModel(), original, args, strength, encoding,
                        deliveryProfile, useRecipeSize, work.Token, exportSource);
                    if (retry is not null)
                        receipt = exportJobs.RecordRetry(receipt, retry);
                }
                Advance(ExportStage.DevelopingSource, "Developing export pixels in Capture One…");
                var result = await Task.Run(async () =>
                {
                    if (strength > 0 && approvedRuntime is not null)
                        approvedRuntime.VerifyPaths(Environment.GetEnvironmentVariable("SPEKTRAFILM_ROOT"), work.Token);
                    var reusableModel = sharedRecipeRender is not null && batch?.RetryModel is { } expectedModel
                        && snapshot.CanReuseExportFrame(expectedModel) ? expectedModel : null;
                    var runtimeFingerprint = reusableModel is not null ? approvedRuntime?.CombinedSha256 : null;
                    var previous = sharedRecipeRender?.Previous;
                    var reused = previous is not null && previous.RuntimeFingerprint == runtimeFingerprint;
                    var developStarted = Stopwatch.GetTimestamp();
                    // A journalled batch entry approved the native model too. Check it
                    // around development even when this job cannot reuse earlier pixels.
                    var modelToVerify = verifiedNativeModel ?? (batch?.Entry?.Retry is not null ? batch.RetryModel : reusableModel);
                    var rendered = reused ? previous!.Frame : modelToVerify is null
                        ? snapshot.RenderExport(null, work.Token, useRecipeSize)
                        : snapshot.RenderVerifiedExport(work.Token, useRecipeSize, modelToVerify);
                    var developMs = reused ? 0 : Stopwatch.GetElapsedTime(developStarted).TotalMilliseconds;
                    var source = rendered.Image;
                    if (source.BitDepth < 16 || source.Description is not { } description
                        || description.Source != snapshot.SourceIdentity
                        || description.Source.VariantId != work.VariantId || description.Source.InputEncoding != input.Space
                        || !description.Describes(source.Width, source.Height, source.BitDepth, source.FloatBytes.Length))
                        throw new InvalidDataException("Capture One did not produce the captured high-bit-depth input for this export.");
                    if (!reused)
                        StartupHook.Log($"Capture One developed {target.SourceFormat} export input at {source.Width} × {source.Height}, {source.BitDepth}-bit {input.Space}.");
                    byte[]? pixels = reused ? previous!.Film : null;
                    double? renderMs = null;
                    if (strength > 0 && !reused)
                    {
                        Advance(ExportStage.RenderingFilm, "Rendering the Spektrafilm look…");
                        await using var exporter = new OpticalRenderer(export: true)
                        {
                            ReportProgress = stage =>
                            {
                                var text = stage switch
                                {
                                    RendererStage.WaitingForGpu => WaitingForGpuMessage,
                                    RendererStage.SourceAccepted => "Checking the source pixels…",
                                    RendererStage.Preparing => "Preparing the film render…",
                                    RendererStage.Vulkan => "Rendering the Spektrafilm look…",
                                    RendererStage.Verifying => "Verifying rendered pixels…",
                                    _ => "Reading the rendered pixels…",
                                };
                                if (!exportStatus.Dispatcher.HasShutdownStarted)
                                    _ = exportStatus.Dispatcher.InvokeAsync(() =>
                                    {
                                        if (receipt?.Stage == ExportStage.RenderingFilm)
                                            exportActivity.Report(work, text);
                                    });
                            },
                        };
                        var renderStarted = Stopwatch.GetTimestamp();
                        pixels = await exporter.RenderAsync(source.Width, source.Height, source.FloatBytes, args, work.Token).ConfigureAwait(false);
                        renderMs = Stopwatch.GetElapsedTime(renderStarted).TotalMilliseconds;
                    }
                    work.Token.ThrowIfCancellationRequested();
                    Advance(ExportStage.Encoding, "Writing the 16-bit export…", rendered.Crop.Width, rendered.Crop.Height);
                    var watermark = recipe?.Watermark;
                    var transparencyOverlay = recipe?.TransparencyOverlay;
                    var annotations = recipe?.Annotations;
                    var hasOverlays = watermark is not null || transparencyOverlay is not null || annotations is not null;
                    var convertsProfile = deliveryProfile.RequiresConversion;
                    var layeredFormat = SpektraExport.SupportsLayers(outputContainer);
                    var editableOverlays = hasOverlays && layeredFormat;
                    var deferOverlays = convertsProfile || editableOverlays;
                    var allocation = deferOverlays && hasOverlays ? RenderAllocation.ProfileImageEncodingWithOverlay
                        : !convertsProfile ? RenderAllocation.ImageEncoding
                        : RenderAllocation.ProfileImageEncoding;
                    using var memory = RenderMemoryBudget.SystemMemory.Reserve(allocation,
                        (long)rendered.Crop.Width * rendered.Crop.Height, "Free memory or choose a smaller Export Recipe.");
                    using var watermarkMemory = watermark is null ? null : RenderMemoryBudget.SystemMemory.Reserve(
                        RenderAllocation.ImageEncoding, (long)watermark.Width * watermark.Height, "Choose a smaller recipe watermark.");
                    using var transparencyMemory = transparencyOverlay is null ? null : RenderMemoryBudget.SystemMemory.Reserve(
                        RenderAllocation.ImageEncoding, (long)transparencyOverlay.Width * transparencyOverlay.Height,
                        "Choose a smaller export size or transparency overlay.");
                    using var annotationsMemory = annotations is null ? null : RenderMemoryBudget.SystemMemory.Reserve(
                        RenderAllocation.ImageEncoding, (long)annotations.Width * annotations.Height, "Choose a smaller export size for the recipe annotations.");
                    var overlays = new List<ExportOverlay.Prepared>(3);
                    if (watermark is not null)
                        overlays.Add(new("Watermark", watermark, watermark.Prepare(deliveryProfile, work.Token)));
                    if (transparencyOverlay is not null)
                        overlays.Add(new("Overlay", transparencyOverlay, transparencyOverlay.Prepare(deliveryProfile, work.Token)));
                    if (annotations is not null)
                        overlays.Add(new("Annotations", annotations, annotations.Prepare(deliveryProfile, work.Token)));
                    var deliveryFormat = convertsProfile ? PixelFormats.Rgba64 : outputFormat;
                    var encodingStarted = Stopwatch.GetTimestamp();
                    var image = DecodeExport(source, pixels, strength, input.Space, encoding, deliveryFormat, rendered.Crop, work.Token, dpi,
                        deferOverlays ? null : overlays);
                    var blendAndCropMs = Stopwatch.GetElapsedTime(encodingStarted).TotalMilliseconds;
                    var profileSetupStarted = Stopwatch.GetTimestamp();
                    var output = deliveryProfile.ConvertSrgb(image, outputFormat);
                    List<PsdLayer>? layers = editableOverlays ? [new PsdLayer("Background", 0, 0, output)] : null;
                    if (deferOverlays && hasOverlays)
                        output = ExportOverlay.Composite(output, rendered.Crop, overlays, work.Token, layers);
                    var profileSetupMs = Stopwatch.GetElapsedTime(profileSetupStarted).TotalMilliseconds;
                    var guides = layeredFormat && recipe?.Guides is { Length: > 0 } availableGuides
                        ? PsdGuide.InOutput(availableGuides, source.Width, source.Height, rendered.Crop) : null;
                    var writeStarted = Stopwatch.GetTimestamp();
                    ExportJobJournal.WithPublicationLease(jobId, () => SpektraExport.SaveApproved(
                        approved, output, work.Token, recipe?.Metadata, deliveryProfile,
                        recipe?.TiffCompression ?? TiffCompressOption.Zip, work.ReportEncoderWrite,
                        publication => receipt = exportJobs.RecordPublication(receipt!, publication with
                        {
                            DeliveryNote = deliveryNote,
                            Counter = numbered?.RecoveryCounter,
                        }),
                        cropPath: recipe?.CropPath, guides: guides, layers: layers is { Count: > 1 } ? layers : null,
                        identifyPublication: batch?.Plan?.Version == 6));
                    outputPublished = true;
                    StartupHook.Log("export.performance.v2", new
                    {
                        JobId = jobId,
                        SourceFormat = target.SourceFormat,
                        SourceBitDepth = source.BitDepth,
                        InputEncoding = input.Id,
                        FilmEncoding = encoding,
                        OutputFormat = outputContainer.ToString().ToUpperInvariant(),
                        TiffCompression = outputContainer == SpektraExport.Format.Tiff ? (recipe?.TiffCompression ?? TiffCompressOption.Zip).ToString() : null,
                        OutputWidth = output.PixelWidth,
                        OutputHeight = output.PixelHeight,
                        ViewerDrainMs = viewerDrainMs,
                        ViewerDrainBeforeApproval = true,
                        NativeDevelopmentMs = developMs,
                        FilmRenderAndTransportMs = renderMs,
                        FilmApplied = pixels is not null,
                        ReusedRecipeRender = reused,
                        BlendAndCropMs = blendAndCropMs,
                        IccProfileSetupMs = profileSetupMs,
                        TransformsDeliveryProfile = deliveryProfile.RequiresConversion,
                        EncoderBytesWritten = work.EncoderBytesWritten,
                        // WIC can evaluate the bitmap transform during encoding.
                        EncodeVerifyAndCommitMs = Stopwatch.GetElapsedTime(writeStarted).TotalMilliseconds,
                        // Count the automated preparation and export. Exclude time spent in Save.
                        TotalMs = viewerDrainMs + Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    });
                    // The recipe set shares one budget across any retained frames.
                    // These buffers count against available memory already.
                    if (sharedRecipeRender is { RetainForNext: true } && runtimeFingerprint is not null && pixels is not null
                        && source.FloatBytes.LongLength + pixels.LongLength <= RecipeRenderCacheLimit
                        && RenderMemoryBudget.SystemMemory.AvailableForNewAllocation is long free && free >= RecipeRenderCacheLimit)
                        sharedRecipeRender.Saved = new(runtimeFingerprint, rendered, pixels);
                    return (output.PixelWidth, output.PixelHeight);
                }, work.Token);
                var counterStatus = form is { IsDisposed: false, Disposing: false } && numbered?.AdvanceCounter is { } advance
                    ? AdvanceNativeExportCounter(advance, jobId) : "";
                var noteText = deliveryNote is null ? "" : Environment.NewLine + deliveryNote;
                Advance(ExportStage.Completed, $"Saved 16-bit Spektrafilm export · {result.PixelWidth} × {result.PixelHeight}{counterStatus}{noteText}",
                    result.PixelWidth, result.PixelHeight, deliveryNote: deliveryNote);
                StartupHook.Log($"Spektrafilm 16-bit export saved at {result.PixelWidth}x{result.PixelHeight}: {approved.Path}");
                return true;

                bool Skip(OutputPathGuard.ApprovedDestination existingOutput)
                {
                    receipt = exportJobs.Accept(work.VariantId, existingOutput.Path);
                    interruptedExport = null;
                    var name = Path.GetFileName(existingOutput.Path);
                    Advance(ExportStage.Skipped, $"Skipped Spektrafilm export · {name} already exists.");
                    StartupHook.Log("export.recipe-skip.v1", new { JobId = receipt.JobId });
                    if (!exportStatus.IsVisible)
                    {
                        try { SubmitNativeExportNotice("Spektrafilm export skipped", "The recipe’s output file already exists."); }
                        catch (Exception error) { StartupHook.Log("Could not display the export skip notice: " + error.Message); }
                    }
                    return true;
                }
            }
        }
        catch (OperationCanceledException error) when (exportWork?.Token.IsCancellationRequested == true)
        {
            ReportStagingCleanup(error);
            Advance(ExportStage.Canceled, "Spektrafilm export canceled.");
            return false;
        }
        catch (Exception error)
        {
            ReportStagingCleanup(error);
            StartupHook.Log("Spektrafilm export failed: " + error);
            var message = error.GetBaseException().Message;
            if (outputPublished && receipt?.Publication?.OutputIdentity is not null)
            {
                exportActivity.Report(exportWork, "The output was saved. Resume the batch to verify its receipt. " + message);
                return false;
            }
            Advance(ExportStage.Failed, $"Spektrafilm export failed. {message}", error: message);
            if (disposed || batch is not null) return false;
            if (interrupted is not null && receipt is null) return false;
            if (receipt is not null)
            {
                if (owner is { IsVisible: true })
                    owner.Title += ExportFailureTitleSuffix;
                else if (!exportStatus.IsVisible)
                    ReportExportFailureNotice(receipt.JobId);
                return false;
            }
            if (owner is { IsVisible: true })
                MessageBox.Show(owner, message, "Could not export with Spektrafilm", MessageBoxButton.OK, MessageBoxImage.Error);
            else
                MessageBox.Show(message, "Could not export with Spektrafilm", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            if (closed is not null)
                form.FormClosed -= closed;
            if (exportWork is { } work)
            {
                exportWork = null;
                try { exportActivity.End(work); }
                finally { work.Dispose(); }
            }
        }

        static void ReportStagingCleanup(Exception error)
        {
            if (error.Data["StagingCleanupError"] is string cleanupError)
                StartupHook.Log("Could not remove the temporary Spektrafilm export: " + cleanupError);
        }

        void Advance(ExportStage stage, string message, int width = 0, int height = 0, string? error = null, string? deliveryNote = null)
        {
            if (receipt is not null)
                receipt = exportJobs.Report(receipt, stage, width, height, error, deliveryNote);
            var current = exportWork;
            if (exportStatus.Dispatcher.CheckAccess())
                exportActivity.Report(current, message);
            else if (!exportStatus.Dispatcher.HasShutdownStarted)
                _ = exportStatus.Dispatcher.InvokeAsync(() =>
                {
                    if (receipt?.Stage == stage) exportActivity.Report(current, message);
                });
        }
    }

    private static async Task<ExportRetryDescriptor?> CaptureRetryDescriptorAsync(HostImageSource.Snapshot snapshot, string? model, OutputPathGuard.OriginalFile original,
        string[] filmArguments, double strength, string encoding, ExportColorProfile profile, bool followRecipe, CancellationToken token,
        FileStream? heldSource = null, string? originalSha256 = null, ReadOnlyMemory<byte> runtimeDigests = default)
    {
        try
        {
            if (model is null)
                return null;
            var recipe = snapshot.Recipe;
            var source = snapshot.SourceIdentity;
            var settings = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Panel = typeof(SpatialPreview).Module.ModuleVersionId,
                source.HostAssemblySha256, source.ProfileSha256, source.InputEncoding, source.SourceFormat,
                Film = filmArguments, strength, encoding, OutputICC = profile.Sha256, profile.SrgbSha256,
                Recipe = recipe is null ? null : new
                {
                    recipe.FormatId, recipe.CropMode, recipe.CropPath, recipe.Guides, recipe.TiffBits, recipe.Width, recipe.Height, recipe.Scale, recipe.IgnoreCrop,
                    recipe.Resolution, recipe.ResolutionUnit, recipe.TiffCompression, recipe.Sharpening, recipe.Omissions,
                    Watermark = recipe.Watermark?.Identity,
                    TransparencyOverlay = recipe.TransparencyOverlay?.Identity,
                    Annotations = recipe.Annotations?.Identity,
                    Metadata = recipe.Metadata.CreateXmp(1, 1),
                },
            });
            return await Task.Run(async () =>
            {
                using var delivery = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                delivery.AppendData(settings);
                if (strength > 0)
                {
                    if (runtimeDigests.IsEmpty)
                    {
                        var root = Environment.GetEnvironmentVariable("SPEKTRAFILM_ROOT");
                        if (root is null) return null;
                        foreach (var relative in RuntimeAssets.RequiredFiles)
                            delivery.AppendData(await HashFile(Path.Combine(root, relative), token).ConfigureAwait(false));
                    }
                    else
                        delivery.AppendData(runtimeDigests.Span);
                }
                var sourceHash = originalSha256;
                if (sourceHash is null)
                {
                    await using var openedSource = heldSource is null ? original.OpenRead() : null;
                    sourceHash = Convert.ToHexString(await SHA256.HashDataAsync(heldSource ?? openedSource!, token).ConfigureAwait(false));
                }
                return new ExportRetryDescriptor(followRecipe, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(model))),
                    sourceHash,
                    Convert.ToHexString(delivery.GetHashAndReset()));
            }, token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StartupHook.Log("Could not record Spektrafilm export retry identity: " + error.GetType().Name);
            return null;
        }

        static async Task<byte[]> HashFile(string path, CancellationToken stop)
        {
            await using var file = OpenForFingerprint(path);
            return await SHA256.HashDataAsync(file, stop).ConfigureAwait(false);
        }
    }

    private static FileStream OpenForFingerprint(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static OutputPathGuard.ApprovedDestination? ExistingRecipeOutput(string path, Func<string, OutputPathGuard.ApprovedDestination> approve)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            var approved = approve(path);
            return approved.AlreadyExists ? approved : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Keep the Save step if the recipe destination cannot be verified.
            return null;
        }
    }

    private static string AdvanceNativeExportCounter(Func<bool> advance, Guid jobId)
    {
        try
        {
            if (advance())
            {
                StartupHook.Log("export.naming-counter.v1", new { JobId = jobId, Outcome = "Advanced" });
                return "";
            }
            StartupHook.Log("export.naming-counter.v1", new { JobId = jobId, Outcome = "Changed" });
            return " · Capture One’s naming changed during export.";
        }
        catch (Exception error)
        {
            StartupHook.Log("export.naming-counter.v1", new { JobId = jobId, Outcome = "Unavailable", Error = error.GetBaseException().Message });
            return " · Capture One’s output counter could not be updated.";
        }
    }

    private void ReportExportFailureNotice(Guid jobId)
    {
        bool shown;
        try { shown = showExportFailureNotice(); }
        catch (Exception error)
        {
            StartupHook.Log("Spektrafilm could not show the native export notification: " + error.GetType().Name);
            shown = false;
        }
        StartupHook.Log("export.failure-notice.v1", new { JobId = jobId, Shown = shown });
    }

    private static bool ShowNativeExportFailureNotice() =>
        SubmitNativeExportNotice("Spektrafilm export failed", "Open the Spektrafilm tool for details.");

    private static bool SubmitNativeExportNotice(string title, string message) =>
        P1.C1.ToastNotificationFactory.CreateAndShowToastNotification(
            new TextOnlyVisualTemplate(title, new[] { message }, P1.C1.CaptureOneAUMID.CaptureOneMainMenuShortcutAppID),
            new ActionTemplate());

    private static string DescribePreviousExport(ExportReceipt? receipt) => receipt?.Stage switch
    {
        null => string.Empty,
        ExportStage.Completed => $"Last Spektrafilm export · {receipt.Width} × {receipt.Height} · {Path.GetFileName(receipt.Destination)}"
            + (receipt.DeliveryNote is { } note ? Environment.NewLine + note : ""),
        ExportStage.Skipped => $"Previous Spektrafilm export skipped · {Path.GetFileName(receipt.Destination)} already exists.",
        ExportStage.Canceled => "Previous Spektrafilm export canceled.",
        ExportStage.Failed => "Previous Spektrafilm export failed. " + receipt.Error,
        _ => "Unfinished Spektrafilm export · " + Path.GetFileName(receipt.Destination),
    };

    private static string? ChooseExportDestination(SaveFileDialog picker, Window? owner) =>
        (owner is { IsVisible: true } ? picker.ShowDialog(owner) : picker.ShowDialog()) == true ? picker.FileName : null;

    private void ClearPreview()
    {
        refresh.Stop();
        CancelComparisonPreview();
        comparisonAttempts.Clear();
        queued = false;
        inputRevision++;
        renderSession.Pending?.Cancel();
        dragging = false;
        viewer.Clear();
        activeVariant = null;
        releaseUnavailablePreviewAt = null;
        originalUnavailable = false;
        ResetSource();
        viewerFrame = null;
        previewDetail = null;
        frameCurrent = false;
        histogram.SetFrame(null);
        showSource.IsEnabled = false;
        savePreview.IsEnabled = false;
        if (renderSession.Pending is null)
            renderSession.ReleaseRenderer();
        status.Text = string.Empty;
    }

    private void ResetSource(bool keepDraftRenderer = false)
    {
        rendererRetry.Reset();
        ResetViewportQuality();
        failedRevision = null;
        lastFailure = null;
        retryViewer.Visibility = Visibility.Collapsed;
        failedSpace = null;
        failedSize = null;
        ReleaseSourceBuffers(keepDraftRenderer);
    }

    private void ResetViewportQuality()
    {
        viewportQuality.Reset();
        viewportSeedPending = true;
    }

    private void ReleaseSourceBuffers(bool keepDraftRenderer)
    {
        renderSession.ClearSource(keepDraftRenderer);
        viewer.ClearRegion();
    }

    private bool CheckSourceProfile(PreviewInputSpace space)
    {
        var now = Environment.TickCount64;
        if (checkedProfileSpace == space && now < nextProfileCheck)
            return checkedProfileHash is not null;
        checkedProfileSpace = space;
        nextProfileCheck = now + 1000;
        var (hash, error) = ReadInputProfile(space);
        if (hash is not null)
        {
            if (string.Equals(checkedProfileHash, hash, StringComparison.Ordinal)) return true;
            if (checkedProfileHash is not null) InvalidateSourceProfile();
            else RequestRefresh();
            checkedProfileHash = hash;
            return true;
        }
        if (checkedProfileHash is not null) InvalidateSourceProfile();
        checkedProfileHash = null;
        ClearFrame(error!, ViewerFailureKind.InputProfileUnavailable);
        return false;
    }

    private (string? Hash, Exception? Error) ReadInputProfile(PreviewInputSpace space)
    {
        try
        {
            var (_, hash) = HostImageSource.ResolvePreviewProfile(space);
            if (unavailableInputProfiles.Remove(space)) UpdateInputProfileItems();
            return (hash, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            var reason = error.GetBaseException().Message;
            if (unavailableInputProfiles.GetValueOrDefault(space) != reason)
            {
                unavailableInputProfiles[space] = reason;
                UpdateInputProfileItems();
            }
            return (null, error);
        }
    }

    private void UpdateInputProfileItems()
    {
        foreach (var chooser in new[] { inputSpace, opticsInputSpace })
        foreach (var profile in OpticalControls.Inputs)
        {
            if (chooser.ItemContainerGenerator.ContainerFromItem(profile) is not ComboBoxItem item) continue;
            var reason = unavailableInputProfiles.GetValueOrDefault(profile.Space);
            if (reason is null)
            {
                item.ClearValue(UIElement.IsEnabledProperty);
                item.ClearValue(FrameworkElement.ToolTipProperty);
            }
            else
            {
                item.IsEnabled = false;
                item.ToolTip = reason;
                ToolTipService.SetShowOnDisabled(item, true);
            }
            AutomationProperties.SetItemStatus(item, reason ?? string.Empty);
        }
    }

    private void ChangeInputProfile(object sender, SelectionChangedEventArgs args)
    {
        if (loading || disposed || sender is not ComboBox chooser) return;
        if (chooser.SelectedItem is OpticalInput input && ReadInputProfile(input.Space).Error is null)
        {
            OnSettingsChanged();
            return;
        }
        // A saved look can retain its unavailable encoding, while a new
        // choice must pass the same profile check used by native development.
        loading = true;
        try { chooser.SelectedItem = args.RemovedItems.OfType<OpticalInput>().FirstOrDefault() ?? OpticalControls.Inputs[0]; }
        finally { loading = false; }
    }

    private void InvalidateSourceProfile()
    {
        renderSession.Pending?.Cancel();
        ResetSource(keepDraftRenderer: true);
        viewer.Clear();
        viewerFrame = null;
        frameCurrent = false;
        showSource.IsEnabled = false;
        RequestRefresh();
    }

    private void SuspendUnavailableSelection(string reason)
    {
        selectionUnavailable = true;
        var now = Environment.TickCount64;
        if (releaseUnavailablePreviewAt is null)
        {
            CancelComparisonPreview();
            // Keep a settled frame warm for a quick catalog switch. In-flight
            // work belongs to the old selection and may finish only to retire.
            releaseUnavailablePreviewAt = now + UnavailablePreviewRetentionMs;
            if (renderSession.Pending is not null)
            {
                inputRevision++;
                queued = true;
                renderSession.Pending.Cancel();
            }
            renderSession.PendingDraft?.Cancel();
            viewer.Suspend(reason);
        }
        else if (releaseUnavailablePreviewAt <= now)
        {
            releaseUnavailablePreviewAt = long.MaxValue;
            ResetSource();
            renderSession.ReleaseRenderer();
            renderSession.ReleaseRenderer(draft: true);
            viewerFrame = null;
            previewDetail = null;
            showSource.IsEnabled = false;
            InvalidateSettledFrame();
            queued = true;
        }
        if (viewer.UnavailableReason != reason)
            viewer.Suspend(reason);
        UpdateViewerStatus();
    }

    private async Task RefreshAsync()
    {
        if (!enabled)
        {
            ClearPreview();
            return;
        }
        if (OutputRenderActive || !renderSession.PreviewWorkersExited.IsCompletedSuccessfully)
            return;
        if ((!queued || selectionUnavailable || originalUnavailable || viewer.IsPausedForProofing
                || renderSession.Pending is not null && !WantsDragPreview)
            && Environment.TickCount64 < nextViewerCheck)
            return;
        nextViewerCheck = Environment.TickCount64 + 350;

        Guid selectedVariant;
        NativeImageRevision revision;
        bool originalAvailable;
        try
        {
            (selectedVariant, revision, originalAvailable) = HostImageSource.GetSelectedSourceState(window);
        }
        catch (InvalidOperationException error)
        {
            SuspendUnavailableSelection(error.Message);
            return;
        }
        selectionUnavailable = false;
        releaseUnavailablePreviewAt = null;
        if (!useSelectedLook(selectedVariant))
            return;
        var newSelection = activeVariant != selectedVariant;
        if (newSelection)
        {
            CancelComparisonPreview();
            viewer.Clear(keepComparisonFrames: true);
            if (renderSession.Pending is not null)
            {
                renderSession.Pending.Cancel();
                renderSession.PendingDraft?.Cancel();
                return;
            }
            activeVariant = selectedVariant;
            ResetSource(keepDraftRenderer: true);
            viewerFrame = null;
            frameCurrent = false;
            histogram.SetFrame(null);
            showSource.IsEnabled = false;
            queued = true;
        }
        if (!originalAvailable)
        {
            if (!originalUnavailable || newSelection)
            {
                CancelComparisonPreview();
                originalUnavailable = true;
                inputRevision++;
                renderSession.Pending?.Cancel();
                ResetSource();
                renderSession.ReleaseRenderer();
                viewerFrame = null;
                frameCurrent = false;
                showSource.IsEnabled = false;
                viewer.Suspend("Reconnect the original image to see Spektrafilm.");
                UpdateViewerStatus();
            }
            return;
        }
        if (originalUnavailable)
        {
            originalUnavailable = false;
            RequestRefresh();
        }
        if (viewer.PauseForProofing())
        {
            CancelComparisonPreview();
            if (renderSession.Pending is { IsCancellationRequested: false } pending)
            {
                // Preserve the queued revision and reject even a late completion.
                inputRevision++;
                queued = true;
                pending.Cancel();
            }
            renderSession.PendingDraft?.Cancel();
            UpdateViewerStatus();
            return;
        }
        var (selectedSpace, encoding) = CurrentColor();
        var space = selectedSpace.Space;
        if (!CheckSourceProfile(space)) return;
        var automatic = ((Choice)previewSize.SelectedItem).Id == "auto";
        if (automatic && renderSession.Pending is null && (viewportSeedPending || renderSession.PendingDraft is null && !dragging))
        {
            var projection = viewer.ProjectedLongEdge(selectedVariant);
            var budget = RenderMemoryBudget.SystemMemory.AvailableForNewAllocation;
            var now = Environment.TickCount64;
            var ratio = renderSession.Source is { } frame ? Math.Min(frame.Width, frame.Height) / (double)Math.Max(frame.Width, frame.Height) : 1;
            if (viewportSeedPending)
            {
                // Initial sizing belongs to settled development even while an old draft is retiring.
                projection ??= viewer.MeasureBeforePaint(selectedVariant);
                viewportSeedPending = projection is null;
                if (viewportQuality.Update(projection, ratio, budget, now, firstFrame: true))
                    RequestRefresh();
            }
            else if (viewportQuality.Update(projection, ratio, budget, now))
                RequestRefresh();
        }
        var retryKey = (selectedVariant, inputRevision, revision);
        if (rendererRetry.IsWaiting(retryKey, Environment.TickCount64)) return;
        var size = ViewerRenderSize;
        var nativeSize = size == "native";
        var longEdge = nativeSize ? 0 : int.Parse(size, CultureInfo.InvariantCulture);
        var dragEdge = DragLongEdge;
        var needsSource = !renderSession.HasSource(selectedVariant, revision, space, size, checkedProfileHash);
        var cropReused = needsSource && renderSession.Pending is null && (frameCurrent || queued)
            && TryReuseAfterCrop(selectedVariant, revision, space, size);
        if (cropReused) needsSource = false;
        var wantsDrag = !needsSource && WantsDragPreview
            && renderSession.Source is { } currentSource && Math.Max(currentSource.Width, currentSource.Height) > dragEdge;
        var admission = RenderCoordination.AdmitPreview(wantsDrag,
            dragReady: renderSession.PendingDraft is null && renderSession.LastDraftRevision != inputRevision,
            settledRunning: renderSession.Pending is not null,
            needsSourceRefresh: needsSource && (failedRevision != revision || failedSpace != space || failedSize != size),
            queued: queued);
        queued = admission.Queued;
        if (admission.Work is PreviewWork.Drag or PreviewWork.Settled && comparisonWork is { IsCompleted: false })
        {
            CancelComparisonPreview();
            queued |= admission.Work == PreviewWork.Settled;
            return;
        }
        if (admission.Work == PreviewWork.Drag)
        {
            if (renderSession.Source is { } liveSource && getSettings() is { } draftLook)
            {
                var draft = CaptureDraftSettings(draftLook, selectedSpace, encoding);
                if (renderSession.Pending is null && await TryRefreshRegionalDraftAsync(selectedVariant, revision, liveSource,
                    selectedSpace, encoding, draft, size, dragEdge))
                    return;
                // A regional failure can finish after another slider edit.
                // Let the next tick capture that generation as one complete look.
                if (draft.Version == inputRevision && draft.Gesture == dragGesture
                    && DraftContextMatches(selectedVariant, liveSource, selectedSpace, encoding, size, dragEdge))
                    await RefreshDraftAsync(selectedVariant, revision, liveSource, selectedSpace, encoding, draft, size, dragEdge);
            }
            return;
        }
        if (admission.Work == PreviewWork.Wait)
        {
            if (!wantsDrag && renderSession.Pending is { Rendering: true, IsCancellationRequested: false })
            {
                if (renderSession.Renderer?.WaitingForGpu == true)
                    status.Text = WaitingForGpuMessage;
                else if (status.Text == WaitingForGpuMessage)
                    status.Text = nativeSize ? "Rendering at native resolution…" : "Rendering Viewer preview…";
            }
            return;
        }

        if (admission.Work != PreviewWork.Settled || getSettings() is not { } look)
        {
            if (viewerFrame is not null)
                ShowFrame(selectedVariant, viewerFrame, refreshPresentation: cropReused);
            if (!needsSource && frameCurrent && !dragging && dragEdge > 0
                && !renderSession.DraftWarmupAttempted && renderSession.PendingDraft is null
                && renderSession.Source is { } fullSource && Math.Max(fullSource.Width, fullSource.Height) > dragEdge
                && getSettings() is { } warmLook)
                await RefreshDraftAsync(selectedVariant, revision, fullSource, selectedSpace, encoding,
                    CaptureDraftSettings(warmLook, selectedSpace, encoding), size, dragEdge, warmup: true);
            if (!needsSource)
                TryStartComparisonPreview(longEdge);
            return;
        }
        queued = false;
        InvalidateSettledFrame();
        failedRevision = null;
        retryViewer.Visibility = Visibility.Collapsed;
        var settingsVersion = inputRevision;
        var started = Stopwatch.GetTimestamp();
        double? nativeDevelopmentMs = null, filmRenderMs = null, bitmapMs = null;
        OpticalRenderReceipt? renderReceipt = null;
        var offered = false;
        using var job = renderSession.BeginSettled();
        try
        {
            status.Text = nativeSize ? "Rendering at native resolution…" : "Rendering Viewer preview…";
            var comparing = CompareSource;
            var strength = comparing ? 0 : look.Strength;
            var optics = strength > 0 ? CaptureSettings() : null;
            var fast = fastSynthesis.IsChecked == true;
            var args = optics is not null
                ? LookRendererOptions.Build(look, selectedSpace.Id, encoding.Id, export: false, draft: false, optics, fast)
                : Array.Empty<string>();
            if (needsSource)
            {
                var initialOptions = optics is not null && (nativeSize || longEdge > InitialPreviewLongEdge)
                    && newSelection && dragEdge > 0 && renderSession.PendingDraft is null
                    ? LookRendererOptions.Build(look, selectedSpace.Id, encoding.Id, export: false, draft: true, optics, fast) : null;
                // The last visible bitmap owns its display pixels. The obsolete
                // float buffers can leave before Capture One develops a replacement.
                ReleaseSourceBuffers(keepDraftRenderer: true);
                var developStarted = Stopwatch.GetTimestamp();
                var target = HostProfile.CaptureTarget(window);
                var snapshot = HostImageSource.Capture(window, target, space);
                var cropIdentity = snapshot.ReadPreviewCropIdentity();
                InitialPreviewDevelopment<HostImageSource.Frame>? initial = initialOptions is null ? null : new(
                    token => snapshot.RenderDraft(Math.Min(dragEdge, InitialPreviewLongEdge), token),
                    TimeSpan.FromSeconds(2),
                    (frame, developmentMs, token) => TryShowInitialPreviewAsync(frame, started, developmentMs,
                        snapshot.AdjustmentKey, selectedVariant, selectedSpace, encoding, strength, initialOptions,
                        dragEdge, settingsVersion, token),
                    error => StartupHook.Log("Spektrafilm initial source: " + error.GetBaseException().Message));
                var developed = await RenderCoordination.DevelopPreviewAsync(token => nativeSize
                    ? snapshot.RenderNativePreview(token)
                    : snapshot.RenderScaledPreview(longEdge, token), initial, job.Token);
                job.Token.ThrowIfCancellationRequested();
                if (!HostImageSource.IsCurrentAvailableSource(window, selectedVariant, snapshot.AdjustmentKey))
                {
                    queued = true;
                    return;
                }
                renderSession.AcceptSource(developed, cropIdentity, size);
                nativeDevelopmentMs = Stopwatch.GetElapsedTime(developStarted).TotalMilliseconds;
                StartupHook.Log($"Capture One developed {target.SourceFormat} input at {developed.Width} × {developed.Height}, {developed.BitDepth}-bit {space} in {nativeDevelopmentMs:F0} ms.");
            }
            if (settingsVersion != inputRevision)
                return;

            var input = renderSession.Source!;
            BitmapSource output;
            if (strength <= 0)
            {
                var display = renderSession.SourceDisplay;
                if (display is null)
                {
                    var bitmapStarted = Stopwatch.GetTimestamp();
                    display = await Task.Run(() => ViewerDisplayBitmap.Convert(input, null, 0, space, encoding.Id, job.Token), job.Token);
                    job.Token.ThrowIfCancellationRequested();
                    if (settingsVersion != inputRevision)
                        return;
                    renderSession.RememberSourceDisplay(display);
                    bitmapMs = Stopwatch.GetElapsedTime(bitmapStarted).TotalMilliseconds;
                }
                output = display;
            }
            else
            {
                renderSession.UseFilmOptions(args);

                var display = renderSession.RenderedDisplay;
                if (display is null || renderSession.RenderedStrength != strength)
                {
                    renderSession.ClearRenderedDisplay();
                    display = null;
                    var completedPixels = renderSession.RenderedPixels;
                    byte[]? packed = null;
                    if (completedPixels is null)
                    {
                        var renderWorker = renderSession.GetRenderer();
                        job.Rendering = true;
                        var packing = PreviewPacking(strength, space, encoding.Id, optics!, look.Mode == "optics_only");
                        OpticalViewerFrame reply;
                        var renderStarted = Stopwatch.GetTimestamp();
                        try
                        {
                            reply = await renderWorker.RenderViewerAsync(input.Width, input.Height, input.FloatBytes, args,
                                job.Token, packing, strength);
                            renderReceipt = reply.Receipt;
                        }
                        finally { job.Rendering = false; }
                        filmRenderMs = Stopwatch.GetElapsedTime(renderStarted).TotalMilliseconds;
                        job.Token.ThrowIfCancellationRequested();
                        if (settingsVersion != inputRevision)
                            return;
                        if (reply.Receipt.PackedDisplay)
                            packed = reply.Pixels;
                        else
                        {
                            completedPixels = reply.Pixels;
                            renderSession.RememberRenderedPixels(completedPixels);
                        }
                    }
                    if (settingsVersion != inputRevision)
                        return;

                    var bitmapStarted = Stopwatch.GetTimestamp();
                    display = await Task.Run(() => packed is not null
                        ? CreateDisplayBitmap(input, packed)
                        : ViewerDisplayBitmap.Convert(input, completedPixels, strength, space, encoding.Id, job.Token), job.Token);
                    job.Token.ThrowIfCancellationRequested();
                    if (settingsVersion != inputRevision)
                        return;
                    renderSession.RememberRenderedDisplay(display, strength);
                    bitmapMs = Stopwatch.GetElapsedTime(bitmapStarted).TotalMilliseconds;
                }
                output = display;
            }
            job.Token.ThrowIfCancellationRequested();
            var publication = RenderCoordination.AssessPreviewResult(settingsVersion == inputRevision,
                () => input.Description is { } description
                    && HostImageSource.IsCurrentAvailableSource(window, selectedVariant, description.Source.AdjustmentKey),
                retrySourceChange: true);
            if (publication == PreviewPublication.RetrySource) queued = true;
            if (publication != PreviewPublication.Present || input.Description is not { } publishedSource)
                return;
            var timing = new ViewerFrameTiming(started, Stopwatch.GetTimestamp(), settingsVersion, size, automatic,
                input.BitDepth, publishedSource.Source.SourceFormat, publishedSource.Source.HostVersion,
                publishedSource.Source.HostAssemblySha256, selectedSpace.Id, encoding.Id, strength > 0,
                nativeDevelopmentMs, filmRenderMs, bitmapMs, renderReceipt);
            var detail = comparing ? "Source preview" : !automatic ? "Live Viewer"
                : viewportQuality.ReducedForMemory ? "Auto Viewer (memory limit)" : "Auto Viewer";
            PublishFrame(selectedVariant, output, ViewerFrameStage.Settled, detail, timing, refreshPresentation: cropReused);
            offered = true;
        }
        catch (OperationCanceledException)
        {
            if (!job.IsCancellationRequested)
                queued = true;
        }
        catch (InsufficientMemoryException) when (automatic && settingsVersion == inputRevision
            && !job.IsCancellationRequested && viewportQuality.ReduceAfterMemoryRefusal())
        {
            renderSession.ReleaseRenderer();
            queued = true;
            status.Text = "Retrying Auto Viewer at a lower resolution…";
            StartupHook.Log("viewer.memory-fallback.v1", new { From = size, To = viewportQuality.SizeId });
        }
        catch (Exception error) when (settingsVersion == inputRevision && !job.IsCancellationRequested
            && (error is RendererConnectionInterruptedException or RendererDeadlineException or RendererDeviceLostException
                or HostImageSource.DevelopmentDeadlineException)
            && rendererRetry.Schedule(retryKey, Environment.TickCount64))
        {
            renderSession.ReleaseRenderer();
            ClearFrame(error);
            queued = true;
            status.Text = error is HostImageSource.DevelopmentDeadlineException
                ? "Retrying Capture One image development…"
                : "Restarting the Spektrafilm Viewer renderer…";
        }
        catch (Exception error) when (settingsVersion == inputRevision)
        {
            failedRevision = revision;
            failedSpace = space;
            failedSize = size;
            ClearFrame(error);
            retryViewer.Visibility = Visibility.Visible;
            StartupHook.Log("viewer.processing-failed.v1", new { ErrorKind = error.GetBaseException().GetType().Name });
        }
        catch (Exception) when (settingsVersion != inputRevision) { }
        finally
        {
            if (!offered)
                TraceUnpublishedViewerWork(ViewerFrameStage.Settled, settingsVersion, started, job.IsCancellationRequested);
            if (!enabled)
                renderSession.ReleaseRenderer();
        }
    }

    private bool TryReuseAfterCrop(Guid variant, NativeImageRevision revision, PreviewInputSpace space, string size)
    {
        if (renderSession.TryReuseSourceAfterCrop(variant, revision, space, size, checkedProfileHash,
            () => HostImageSource.ReadPreviewCropIdentity(window, variant, revision)) is not { } previous)
            return false;

        // Native development covers the full canvas. The existing bitmap is
        // presented using the native Viewer's new transform and crop clip.
        StartupHook.Log("viewer.crop.reused.v1", new { Previous = previous.Geometry, Current = revision.Geometry });
        return true;
    }

    private DraftRenderSettings CaptureDraftSettings(LookSettings look, OpticalInput input, OpticalOption encoding) =>
        new(look.Strength, look.Strength > 0 ? RendererOptions(look, input.Id, encoding.Id, draft: true) : Array.Empty<string>(),
            inputRevision, dragGesture);

    private async Task<bool> TryRefreshRegionalDraftAsync(Guid variant, NativeImageRevision revision,
        HostImageSource.Frame frame, OpticalInput input, OpticalOption encoding, DraftRenderSettings draft, string viewerSize, int dragEdge)
    {
        if (renderSession.Renderer is not { SupportsPackedRegion: true } worker || draft.Strength <= 0
            || !opticsOnly && SelectedOpticalChoice("grain-model") == "synthesis")
            return false;
        if ((!opticsOnly && values["enlarger-scale"].Value != 1)
            && (!worker.SupportsPackedEnlargerAlpha || draft.Strength != 1 || encoding.Id != "srgb"))
            return false;
        if (!viewer.TryGetDragRegion(variant, frame.Width, frame.Height, dragEdge, out var region))
            return false;
        double? strength = null;
        var colorConversion = encoding.Id != "srgb" || draft.Strength < 1 && input.Space != PreviewInputSpace.Srgb;
        if (colorConversion || draft.Strength < 1)
        {
            if (colorConversion ? !worker.SupportsPackedColorStrength : !worker.SupportsPackedSrgbStrength)
                return false;
            strength = draft.Strength;
        }

        using var job = renderSession.TryBeginDraft(usesDraftWorker: false);
        if (job is null)
            return true;
        renderSession.LastDraftRevision = draft.Version;
        var started = Stopwatch.GetTimestamp();
        try
        {
            var pixels = await worker.RenderRegionAsync(frame.Width, frame.Height, frame.FloatBytes, draft.Arguments, region,
                job.Token, strength, colorConversion);
            if (pixels is null)
                return false;
            var filmMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var receipt = worker.LastRender;
            var bitmapStarted = Stopwatch.GetTimestamp();
            var bitmap = await Task.Run(() => CreateDisplayBitmap(region.Width, region.Height, pixels), job.Token);
            job.Token.ThrowIfCancellationRequested();
            if (draft.Gesture != dragGesture || !DraftContextMatches(variant, frame, input, encoding, viewerSize, dragEdge)
                || !HostImageSource.IsCurrentAvailableSource(window, variant, revision))
                return true;
            var timing = BriefPaintTiming(frame, ViewerFrameStage.Drag, started, draft.Version, dragEdge, input, encoding,
                draft.Strength, null, filmMs, Stopwatch.GetElapsedTime(bitmapStarted).TotalMilliseconds, receipt);
            return viewer.ShowRegion(variant, bitmap, region, frame.Width, frame.Height,
                timing is { } sample ? sample with { Region = region } : null);
        }
        catch (OperationCanceledException) { return true; }
        catch (Exception error)
        {
            StartupHook.Log("Spektrafilm regional Viewer preview: " + error.GetBaseException().Message);
            return draft.Gesture != dragGesture || !DraftContextMatches(variant, frame, input, encoding, viewerSize, dragEdge);
        }
    }

    private bool DraftContextMatches(Guid variant, HostImageSource.Frame frame, OpticalInput input, OpticalOption encoding,
        string viewerSize, int dragEdge) =>
        WantsDragPreview && !OutputRenderActive && activeVariant == variant && ReferenceEquals(renderSession.Source, frame)
        && CurrentColor() == new OpticalColorEncoding(input, encoding)
        && ViewerRenderSize == viewerSize && DragLongEdge == dragEdge;

    private async Task TryShowInitialPreviewAsync(HostImageSource.Frame frame, long started, double nativeDevelopmentMs,
        NativeImageRevision revision, Guid variant, OpticalInput inputColor, OpticalOption encoding, double strength, string[] args,
        int dragEdge, int version, CancellationToken token)
    {
        if (version != inputRevision || DragLongEdge != dragEdge)
            return;
        using var work = renderSession.TryBeginDraft(token);
        if (work is null)
            return;
        var stop = work.Token;
        var offered = false;
        try
        {
            var worker = renderSession.GetRenderer(draft: true);
            var packed = strength == 1 && encoding.Id == "srgb";
            var filmStarted = Stopwatch.GetTimestamp();
            var pixels = await worker.RenderAsync(frame.Width, frame.Height, frame.FloatBytes, args, stop, packed);
            var filmMs = Stopwatch.GetElapsedTime(filmStarted).TotalMilliseconds;
            var receipt = worker.LastRender;
            var bitmapStarted = Stopwatch.GetTimestamp();
            var display = await Task.Run(() => packed ? CreateDisplayBitmap(frame, pixels)
                : ViewerDisplayBitmap.Convert(frame, pixels, strength, inputColor.Space, encoding.Id, stop), stop);
            var bitmapMs = Stopwatch.GetElapsedTime(bitmapStarted).TotalMilliseconds;
            stop.ThrowIfCancellationRequested();
            var publication = RenderCoordination.AssessPreviewResult(
                version == inputRevision && DragLongEdge == dragEdge && !OutputRenderActive,
                () => HostImageSource.IsCurrentAvailableSource(window, variant, revision));
            if (publication != PreviewPublication.Present)
                return;
            var timing = BriefPaintTiming(frame, ViewerFrameStage.Initial, started, version,
                Math.Min(dragEdge, InitialPreviewLongEdge), inputColor, encoding,
                strength, nativeDevelopmentMs, filmMs, bitmapMs, receipt);
            PublishFrame(variant, display, ViewerFrameStage.Initial, "Loading Viewer preview", timing);
            offered = true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && stop.IsCancellationRequested) { }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            StartupHook.Log("Spektrafilm initial preview: " + error.GetBaseException().Message);
        }
        finally
        {
            if (!offered) TraceUnpublishedViewerWork(ViewerFrameStage.Initial, version, started, stop.IsCancellationRequested);
        }
    }

    private async Task RefreshDraftAsync(Guid selectedVariant, NativeImageRevision revision,
        HostImageSource.Frame input, OpticalInput inputColor, OpticalOption encoding, DraftRenderSettings draft,
        string viewerSize, int dragEdge, bool warmup = false)
    {
        using var job = renderSession.TryBeginDraft(warmup: warmup);
        if (job is null)
            return;
        renderSession.DraftWarmupAttempted = true;
        if (!warmup)
            renderSession.LastDraftRevision = draft.Version;
        var args = draft.Arguments;
        var started = Stopwatch.GetTimestamp();
        double? filmMs = null;
        OpticalRenderReceipt? receipt = null;
        var offered = false;
        try
        {
            var frame = renderSession.DraftPyramid.Find(input, dragEdge, inputColor.Space);
            if (frame is null)
            {
                frame = await Task.Run(() => ViewerDraftSource.Downsample(input, dragEdge, job.Token, inputColor.Space), job.Token);
                job.Token.ThrowIfCancellationRequested();
                renderSession.DraftPyramid.Remember(input, dragEdge, inputColor.Space, frame);
            }
            var cached = draft.Strength > 0 ? renderSession.DraftResult : null;
            var pack = draft.Strength == 1 && encoding.Id == "srgb";
            if (draft.Strength > 0 && (cached is not { } previous || !args.SequenceEqual(previous.Arguments)
                || previous.Packed && !pack))
            {
                renderSession.ClearDraftResult();
                var worker = renderSession.GetRenderer(draft: true);
                var filmStarted = Stopwatch.GetTimestamp();
                var rendered = await (warmup
                    ? worker.WarmPreviewAsync(frame.Width, frame.Height, frame.FloatBytes, args, job.Token, pack)
                    : worker.RenderAsync(frame.Width, frame.Height, frame.FloatBytes, args, job.Token, pack));
                filmMs = Stopwatch.GetElapsedTime(filmStarted).TotalMilliseconds;
                receipt = worker.LastRender;
                job.Token.ThrowIfCancellationRequested();
                cached = (args, rendered, pack);
                renderSession.RememberDraftResult(cached.Value);
            }
            if (warmup)
                return;
            var bitmapStarted = Stopwatch.GetTimestamp();
            var output = await Task.Run(() => cached is { Packed: true } packed
                ? CreateDisplayBitmap(frame, packed.Pixels)
                : ViewerDisplayBitmap.Convert(frame, cached?.Pixels, draft.Strength, inputColor.Space, encoding.Id, job.Token), job.Token);
            var bitmapMs = Stopwatch.GetElapsedTime(bitmapStarted).TotalMilliseconds;
            job.Token.ThrowIfCancellationRequested();
            // A brief frame may trail slider motion, as long as the gesture and its source are still current.
            var publication = RenderCoordination.AssessPreviewResult(
                draft.Gesture == dragGesture && DraftContextMatches(selectedVariant, input, inputColor, encoding, viewerSize, dragEdge),
                () => HostImageSource.IsCurrentAvailableSource(window, selectedVariant, revision));
            if (publication != PreviewPublication.Present)
                return;

            var timing = BriefPaintTiming(frame, ViewerFrameStage.Drag, started, draft.Version, dragEdge, inputColor, encoding,
                draft.Strength, null, filmMs, bitmapMs, receipt);
            PublishFrame(selectedVariant, output, ViewerFrameStage.Drag, "Drag preview", timing);
            offered = true;
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) when (!WantsDragPreview || selectionUnavailable) { }
        catch (Exception error)
        {
            StartupHook.Log("Spektrafilm drag preview: " + error.GetBaseException().Message);
        }
        finally
        {
            if (!offered && !warmup) TraceUnpublishedViewerWork(ViewerFrameStage.Drag, draft.Version, started, job.IsCancellationRequested);
        }
    }

    private static ViewerFrameTiming? BriefPaintTiming(HostImageSource.Frame source, ViewerFrameStage stage, long started,
        int version, int requestedEdge, OpticalInput input, OpticalOption encoding, double strength,
        double? nativeMs, double? filmMs, double bitmapMs, OpticalRenderReceipt? receipt)
    {
        if (source.Description is not { } description) return null;
        var identity = description.Source;
        return new ViewerFrameTiming(started, Stopwatch.GetTimestamp(), version,
            requestedEdge.ToString(CultureInfo.InvariantCulture), false, source.BitDepth, identity.SourceFormat, identity.HostVersion,
            identity.HostAssemblySha256, input.Id, encoding.Id, strength > 0, nativeMs, filmMs, bitmapMs, receipt, stage);
    }

    private void TraceUnpublishedViewerWork(ViewerFrameStage stage, int version, long started, bool canceled) =>
        ViewerFrameTiming.LogUnpublished(stage, version, started,
            canceled ? "Canceled" : version != inputRevision ? "Superseded" : "Unavailable");

    private string ViewerRenderSize => ((Choice)previewSize.SelectedItem).Id switch
    {
        "auto" => viewportQuality.SizeId,
        var manual => manual,
    };

    private async Task DrainPreviewWorkersAsync(CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        CancelComparisonPreview();
        if (comparisonWork is { IsCompleted: false } companion)
            await companion.WaitAsync(token);
        if (await renderSession.DrainWorkersAsync(token))
            StartupHook.Log($"Spektrafilm Viewer renderer processes exited before export in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms.");
    }

    private void ClearFrame(Exception error, ViewerFailureKind? failure = null)
    {
        lastFailure = failure ?? (error switch
        {
            HostImageSource.DevelopmentDeadlineException => ViewerFailureKind.NativeDevelopmentTimedOut,
            RendererDeadlineException => ViewerFailureKind.RendererTimedOut,
            RendererConnectionInterruptedException => ViewerFailureKind.RendererConnectionLost,
            RendererDeviceLostException => ViewerFailureKind.DeviceLost,
            InsufficientMemoryException => ViewerFailureKind.MemoryLimit,
            FileNotFoundException or DirectoryNotFoundException => ViewerFailureKind.RequiredFileUnavailable,
            _ => ViewerFailureKind.ProcessingFailure,
        });
        viewer.Clear();
        viewerFrame = null;
        frameCurrent = false;
        histogram.SetFrame(null);
        savePreview.IsEnabled = false;
        nextViewerCheck = Environment.TickCount64 + 350;
        var message = error.GetBaseException().Message;
        if (status.Text != message)
            StartupHook.Log(error.ToString());
        status.Text = message;
    }

    private void PublishFrame(Guid variant, BitmapSource frame, ViewerFrameStage stage, string detail,
        ViewerFrameTiming? timing, bool refreshPresentation = false)
    {
        lastFailure = null;
        viewer.ClearRegion();
        viewerFrame = frame;
        frameCurrent = stage == ViewerFrameStage.Settled;
        if (frameCurrent) showSource.IsEnabled = true;
        previewDetail = detail;
        if (timing is { } firstPaint) viewer.TrackFirstPaint(frame, firstPaint);
        ShowFrame(variant, frame, refreshPresentation);
    }

    private void ShowFrame(Guid variant, BitmapSource frame, bool refreshPresentation = false)
    {
        nextViewerCheck = Environment.TickCount64 + 350;
        var showSource = CompareSource;
        viewer.Show(variant, frame, refreshPresentation, showSource);
        if (frameCurrent && !showSource && renderSession.Source?.Description?.Source is { } source && source.VariantId == variant)
            viewer.RememberComparisonFrame(variant, frame, source.AdjustmentKey);
        UpdateViewerStatus();
    }

    private void OnViewerLayoutChanged()
    {
        if (disposed || !enabled) return;
        nextViewerCheck = 0;
        refresh.Start();
    }

    internal DisplayProfileDiagnostic.Presentation ReadDisplayPresentation() =>
        DisplayProfileDiagnostic.Read(window, viewer.ReadDisplaySurface());

    private void UpdateViewerStatus()
    {
        if (!enabled || OutputRenderActive)
            return;
        var message = viewer.UnavailableReason;
        if (message is null && viewerFrame is { } frame)
            message = $"{previewDetail} · {frame.PixelWidth} × {frame.PixelHeight}";
        if (message is not null && status.Text != message)
            status.Text = message;
        histogram.SetFrame(viewer.UnavailableReason is null && frameCurrent ? viewerFrame : null, CompareSource);
        savePreview.IsEnabled = viewerFrame is not null && frameCurrent && !saveInProgress && viewer.UnavailableReason is null;
    }

    private Task SavePreviewAsync() => SavePreviewWithDestinationAsync(ChooseExportDestination);

    private async Task SavePreviewWithDestinationAsync(Func<SaveFileDialog, Window?, string?> chooseDestination)
    {
        if (disposed || !frameCurrent || viewerFrame is not { } frame || saveInProgress)
            return;
        var stop = lifetime.Token;
        try
        {
            var target = HostProfile.CaptureTarget(window);
            if (target.VariantId != activeVariant)
                return;
            var picker = new SaveFileDialog
            {
                Filter = "PNG image|*.png",
                FileName = "Spektrafilm preview.png",
                AddExtension = true,
                DefaultExt = ".png",
            };
            var destination = chooseDestination(picker, Window.GetWindow(savePreview));
            if (destination is null)
                return;

            stop.ThrowIfCancellationRequested();
            var approved = OutputPathGuard.Approve(destination, target.SourcePath);
            saveInProgress = true;
            savePreview.IsEnabled = false;
            await Task.Run(() => approved.Write(stream =>
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(frame, null, null,
                    new ReadOnlyCollection<ColorContext>(new[] { new ColorContext(PixelFormats.Bgra32) })));
                encoder.Save(stream);
            }, stop), stop);
            StartupHook.Log("Saved the sRGB Viewer preview as PNG.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!disposed)
                MessageBox.Show(error.GetBaseException().Message, "Could not save Spektrafilm preview", MessageBoxButton.OK, MessageBoxImage.Error);
            StartupHook.Log(error.ToString());
        }
        finally
        {
            saveInProgress = false;
            if (!disposed) UpdateViewerStatus();
        }
    }

    internal string[] RendererOptions(LookSettings look, string inputColor, string outputColor, bool export = false, bool draft = false) =>
        LookRendererOptions.Build(look, inputColor, outputColor, export, draft, CaptureSettings(), fastSynthesis.IsChecked == true);

    private static BitmapSource CreateDisplayBitmap(HostImageSource.Frame frame, byte[] pixels) =>
        CreateDisplayBitmap(frame.Width, frame.Height, pixels);

    private static BitmapSource CreateDisplayBitmap(int width, int height, byte[] pixels)
    {
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    private static BitmapSource DecodeExport(HostImageSource.Frame frame, byte[]? rendered, double strength,
        PreviewInputSpace space, string outputEncoding, PixelFormat format, System.Drawing.Rectangle crop, CancellationToken token, double dpi,
        IReadOnlyList<ExportOverlay.Prepared>? overlays)
    {
        var transform = new SrgbDelivery(space, outputEncoding, strength);
        var hasAlpha = format == PixelFormats.Rgba64;
        var channels = hasAlpha ? 4 : 3;
        var stride = checked(crop.Width * channels * sizeof(ushort));
        var pixels = ExportPixels.Encode(frame.Width, crop, frame.FloatBytes, rendered, transform, hasAlpha, token);
        if (overlays is not null)
            foreach (var overlay in overlays)
                overlay.Source.Composite(pixels, channels, crop, overlay.Pixels, token);
        var image = BitmapSource.Create(crop.Width, crop.Height, dpi, dpi, format, null, pixels, stride);
        image.Freeze();
        return image;
    }

    private readonly record struct DraftRenderSettings(double Strength, string[] Arguments, int Version, int Gesture);
    private sealed record Choice(string Id, string Label);
    private sealed record DragSize(int LongEdge, string Label);
    internal sealed record Settings(Dictionary<string, double> Numbers, Dictionary<string, string> Selections, Dictionary<string, bool> Switches);
}
