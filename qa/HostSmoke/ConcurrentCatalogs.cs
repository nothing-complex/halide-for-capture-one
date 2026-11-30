using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

public static partial class StartupHook
{
    private static async Task TestConcurrentNativeCatalogs(Assembly assembly, Type hook, object hosted, object panel,
        object spatial, object firstWindow, object store, Guid variant, string firstPath, string secondPath)
    {
        var measureInactiveViewer = Environment.GetEnvironmentVariable("SPEKTRAFILM_HOST_INACTIVE_VIEWER") == "1";
        Check(Path.GetDirectoryName(firstPath) == Path.Combine(folder, "A") && Path.GetDirectoryName(secondPath) == Path.Combine(folder, "B")
            && File.Exists(firstPath) && File.Exists(secondPath), "both concurrent catalogs belong to this dedicated fixture");
        var access = assembly.GetType("HostDocumentAccess", true)!;
        var manager = Prop(access.GetMethod("Current", Flags)!.Invoke(null, null)!, "Instance")!;
        var catalogA = Prop(manager, "ActiveDocument")!;
        object? Active() => Prop(manager, "ActiveDocument");
        object[] OpenDocuments() => ((IEnumerable)Call(manager, "GetOpenDocuments")!).Cast<object>().ToArray();
        Forms.Form? MainForm(object document) => (Forms.Form?)access.GetMethod("MainForm", Flags)!.Invoke(null, new[] { document });
        bool Matches(object document, string path) => string.Equals((string)Prop(document, "Path")!, path, StringComparison.OrdinalIgnoreCase);
        async Task WaitFor(Func<bool> predicate, string activity)
        {
            var started = Stopwatch.GetTimestamp();
            while (!predicate())
            {
                if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(24)) throw new TimeoutException(activity);
                await Task.Delay(60);
            }
        }
        var enabled = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var exposure = Field(panel, "exposure")!;
        var value = exposure.GetType().GetProperty("Value", Flags)!;
        var viewer = Field(spatial, "viewer")!;
        var picker = (ComboBox)Field(spatial, "previewSize")!;
        picker.SelectedItem = picker.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "2048");
        enabled.IsChecked = true;
        value.SetValue(exposure, 1.25);
        await WaitFor(() => Prop(viewer, "HasPainted") is true && Field(spatial, "frameCurrent") is true
            && Field(spatial, "pending") is null, "A did not paint its first settled frame.");
        var lookPath = (string)Call(store, "GetPath", variant)!;
        var savedA = File.ReadAllBytes(lookPath);
        var approvedGroup = File.Exists(Path.Combine(folder, "approved-launch-plan.json"));
        // Opening the second native window can retire A before OpenDocument returns.
        var firstWorker = approvedGroup && Field(spatial, "renderer") is { } firstRenderer
            ? Field(firstRenderer, "process") as Process : null;
        using var originalWorker = firstWorker is { HasExited: false } ? Process.GetProcessById(firstWorker.Id) : null;
        if (approvedGroup)
            Check(originalWorker is not null, "the first catalog has a live renderer before native open changes focus");
        var hookField = hook.GetField("hostedTool", Flags)!;
        var creation = firstWindow.GetType().Assembly.GetType("P1.C1.Components.Document.DocumentCreationHelper", true)!;
        var open = creation.GetMethod("OpenDocument", Flags)!;
        var settingsType = firstWindow.GetType().Assembly.GetType("P1.C1.ApplicationSettings", true)!;
        var settings = settingsType.GetProperty("Default", Flags)!.GetValue(null)!;
        var allowMultiple = settingsType.GetProperty("MultipleSessions", Flags)!;
        var previous = allowMultiple.GetValue(settings);
        var approvedVerified = false;
        var restoredSessionVerified = false;
        try
        {
            allowMultiple.SetValue(settings, true);
            // This qualification needs the approved catalog and two successive Sessions.
            // The separate concurrent-catalog teardown campaign owns closing catalog A.
            if (File.Exists(Path.Combine(folder, "session-restore-tool.txt"))
                && Environment.GetEnvironmentVariable("SPEKTRAFILM_HOST_SESSION") is { Length: > 0 } restoreSession)
            {
                await TestNativeSessionIsolation(assembly, manager, open, access, catalogA, (Forms.Form)firstWindow,
                    panel, viewer, lookPath, savedA, restoreSession);
                restoredSessionVerified = true;
                return;
            }
            // The native File > Open command uses this helper to create its window.
            var result = open.Invoke(null, new object?[] { secondPath, null, false, null, false, true, null });
            File.AppendAllText(Path.Combine(folder, "host-smoke.log"), $"Native concurrent catalog open result {result}.{Environment.NewLine}");
            await WaitFor(() => OpenDocuments().Any(document => Matches(document, secondPath)), "Capture One did not open the second disposable catalog.");
            var catalogB = OpenDocuments().Single(document => Matches(document, secondPath));
            await WaitFor(() => MainForm(catalogB) is { IsHandleCreated: true }, "Capture One did not create the second catalog window.");
            var secondWindow = MainForm(catalogB)!;
            Check(OpenDocuments().Length >= 2 && Matches(catalogA, firstPath) && !ReferenceEquals(secondWindow, firstWindow),
                "the licensed process contains two actual catalogs with separate native windows");
            if (approvedGroup)
            {
                await VerifyApprovedCatalogs(catalogB, secondWindow);
                approvedVerified = true;
                return;
            }
            for (var iteration = 0; iteration < 3; iteration++)
            {
                if (iteration == 1 && Environment.GetEnvironmentVariable("SPEKTRAFILM_HOST_DEVELOPMENT_LEASE") == "1")
                    await SwitchDuringLateDevelopment(catalogB, secondWindow);
                else
                {
                    _ = Call(manager, "SetActiveDocument", catalogB);
                    secondWindow.Activate();
                    await WaitFor(() => ReferenceEquals(Active(), catalogB), "The second catalog did not become active.");
                }
                await Task.Delay(650);
                Check(Prop(viewer, "HasPainted") is false && Prop(panel, "IsSpektraExportActive") is false,
                    "the unapproved second catalog cannot paint or export the first catalog's film look");
                Check(Directory.EnumerateDirectories(Path.Combine(folder, "Variant looks")).Count() == 1
                    && File.ReadAllBytes(lookPath).SequenceEqual(savedA), "focus switching does not create an unapproved look directory or edit the old look");
                var originalForm = MainForm(catalogA) ?? throw new InvalidOperationException("Capture One lost the original window.");
                if (!originalForm.Visible) originalForm.Show();
                originalForm.BringToFront();
                originalForm.Activate();
                var firstActivated = Call(manager, "SetActiveDocument", catalogA);
                File.AppendAllText(Path.Combine(folder, "host-smoke.log"),
                    $"Reactivating A returned {firstActivated}; A active {ReferenceEquals(Active(), catalogA)}; visible {originalForm.Visible}; " +
                    $"enabled {originalForm.Enabled}; focused {originalForm.ContainsFocus}.{Environment.NewLine}");
                try
                {
                    await WaitFor(() => ReferenceEquals(Active(), catalogA) && Prop(viewer, "HasPainted") is true,
                        "Returning to the opted-in catalog did not restore its frame.");
                }
                catch (TimeoutException error)
                {
                    var target = assembly.GetType("HostProfile", true)!.GetMethod("CaptureTarget", Flags)!;
                    string accessState;
                    try { accessState = Prop(target.Invoke(null, new object[] { originalForm })!, "VariantId")!.ToString()!; }
                    catch (TargetInvocationException failure) { accessState = failure.GetBaseException().Message; }
                    throw new TimeoutException($"{error.Message} Active A {ReferenceEquals(Active(), catalogA)}, manager A path " +
                        $"{Equals(Prop(manager, "ActiveDocumentPath"), firstPath)}, current owner {ReferenceEquals(hookField.GetValue(null), hosted)}, " +
                        $"source {accessState}, panel variant {Prop(panel, "DisplayedVariant")}, enabled {enabled.IsChecked}/{enabled.IsEnabled}, " +
                        $"Viewer {Prop(spatial, "Health")}/{Prop(viewer, "UnavailableReason")}, pending drain " +
                        $"{(Field(spatial, "previewWorkersExited") as Task)?.Status}.", error);
                }
                Check(ReferenceEquals(hookField.GetValue(null), hosted) && Equals(value.GetValue(exposure), 1.25),
                    "the exact native tool and film state return when the opted-in catalog resumes");
                if (measureInactiveViewer)
                {
                    await VerifyInactiveViewer(catalogB, secondWindow);
                    File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} inactive native Viewer assertions");
                    return;
                }
            }

            var worker = Field(spatial, "renderer") is { } renderer ? Field(renderer, "process") as Process : null;
            using var workerProbe = worker is { HasExited: false } ? Process.GetProcessById(worker.Id) : null;
            Check(workerProbe is not null, "the approved window has a live renderer to check during teardown");
            var exportField = hook.GetField("exportHook", Flags)!;
            var originalExport = exportField.GetValue(null);
            if (Environment.GetEnvironmentVariable("SPEKTRAFILM_HOST_DEVELOPMENT_LEASE") == "1")
                await CloseWithAcceptedExport(catalogB, secondWindow);
            else
                await CloseFirstForm(catalogB, secondWindow);
            await WaitFor(() => ((Forms.Form)firstWindow).IsDisposed && !OpenDocuments().Any(document => Matches(document, firstPath)),
                "Native close did not remove the approved document window.");
            await WaitFor(() => hookField.GetValue(null) is null && Field(spatial, "disposed") is true
                && (workerProbe is null || workerProbe.HasExited), "The closed native window retained its tool or live worker.");
            Check(ReferenceEquals(Active(), catalogB) && exportField.GetValue(null) is null && Prop(panel, "IsSpektraExportActive") is false,
                "closing the approved window detaches its native Export bridge while the unapproved window stays open");
            Check(Field(hosted, "disposed") is true && Field(panel, "disposed") is true && Prop(viewer, "HasPainted") is false,
                "the old tool, panel and viewer are disposed after closing the approved window");
            Check(File.ReadAllBytes(lookPath).SequenceEqual(savedA), "closing the approved window preserves the exact saved look");

            _ = open.Invoke(null, new object?[] { firstPath, null, false, null, false, true, null });
            await WaitFor(() => OpenDocuments().Any(document => Matches(document, firstPath)), "Capture One did not reopen the approved catalog.");
            catalogA = OpenDocuments().Single(document => Matches(document, firstPath));
            await WaitFor(() => MainForm(catalogA) is { IsHandleCreated: true }, "The reopened catalog did not receive a native form.");
            var replacement = MainForm(catalogA)!;
            if (!replacement.Visible) replacement.Show();
            replacement.BringToFront();
            replacement.Activate();
            _ = Call(manager, "SetActiveDocument", catalogA);
            await WaitFor(() => ReferenceEquals(Active(), catalogA) && hookField.GetValue(null) is { } current
                && !ReferenceEquals(current, hosted) && Prop(current, "IsSpektraExportActive") is true,
                "The reopened catalog did not attach an independent tool and Export bridge.");
            var reopened = hookField.GetValue(null)!;
            var reopenedPanel = Field(reopened, "panel")!;
            var reopenedViewer = Field(Field(reopenedPanel, "opticalPreview")!, "viewer")!;
            await WaitFor(() => Prop(reopenedViewer, "HasPainted") is true, "The reopened catalog did not paint the stored look.");
            Check(!ReferenceEquals(firstWindow, replacement) && !ReferenceEquals(panel, reopenedPanel)
                && exportField.GetValue(null) is { } reopenedExport && !ReferenceEquals(originalExport, reopenedExport),
                "reopening the approved catalog creates an independent native form and plugin panel in the same process");
            Check(Prop(Field(reopenedPanel, "exposure")!, "Value") is 1.25
                && Equals(Prop(reopenedPanel, "DisplayedVariant"), variant) && File.ReadAllBytes(lookPath).SequenceEqual(savedA),
                "reopening loads the exact original variant and durable film settings");
            Check(!secondWindow.IsDisposed && OpenDocuments().Contains(catalogB),
                "the unapproved window remains independent across teardown and replacement");
            if (Environment.GetEnvironmentVariable("SPEKTRAFILM_HOST_SESSION") is { Length: > 0 } sessionPath)
            {
                Call(manager, "CloseDocument", secondPath);
                await WaitFor(() => !OpenDocuments().Any(document => Matches(document, secondPath)),
                    "The second catalog did not close before the session fixture.");
                await TestNativeSessionIsolation(assembly, manager, open, access, catalogA, replacement, reopenedPanel,
                    reopenedViewer, lookPath, savedA, sessionPath);
            }
        }
        finally
        {
            try
            {
                // The approved-window export fixture ends in-session. Its runner owns process cleanup.
                if (!approvedGroup && !measureInactiveViewer && OpenDocuments().Any(document => Matches(document, secondPath)))
                    Call(manager, "CloseDocument", secondPath);
            }
            finally { allowMultiple.SetValue(settings, previous); }
            if (restoredSessionVerified)
                File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native Session restore assertions");
            if (approvedVerified)
                File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} approved concurrent catalog assertions");
        }
        await WaitFor(() => !OpenDocuments().Any(document => Matches(document, secondPath)) && ReferenceEquals(Active(), catalogA),
            "Closing the second catalog did not leave the first actual document active.");
        Check(File.ReadAllBytes(lookPath).SequenceEqual(savedA), "closing a different native catalog preserves the approved saved look");
        File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} concurrent native catalog assertions");

        async Task VerifyApprovedCatalogs(object catalogB, Forms.Form secondWindow)
        {
            var exportField = hook.GetField("exportHook", Flags)!;
            var panelB = await Activate(catalogB, secondWindow);
            Check(Equals(Prop(panelB, "DisplayedVariant"), variant) && ReadExposure(panelB) == 0,
                "the approved second catalog opens the same native variant UUID with its own default look");
            var firstExportScope = ExportScope(panel);
            var secondExportScope = ExportScope(panelB);
            var storeB = Field(panelB, "looks")!;
            var pathB = (string)Call(storeB, "GetPath", variant)!;
            Check(!string.Equals(pathB, lookPath, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(firstExportScope, secondExportScope, StringComparison.OrdinalIgnoreCase),
                "identical native IDs select separate saved-look and export journal folders");
            await WaitFor(() => Field(hosted, "disposed") is true && originalWorker!.HasExited && Prop(viewer, "HasPainted") is false,
                "Catalog A left a live render or attachment after B took ownership.");
            Check(Field(panel, "disposed") is true, "closing the inactive integration releases its native subscriptions and worker");

            var exposureB = Field(panelB, "exposure")!;
            exposureB.GetType().GetProperty("Value", Flags)!.SetValue(exposureB, -.75);
            await WaitFor(() => File.Exists(pathB) && Painted(panelB), "The second catalog did not paint and persist its edited look.");
            var savedB = File.ReadAllBytes(pathB);
            Check(ReadExposure(panelB) == -.75 && !savedB.SequenceEqual(savedA)
                && File.ReadAllBytes(lookPath).SequenceEqual(savedA), "editing the second window commits its look without changing the first");

            var activeA = await Activate(catalogA, (Forms.Form)firstWindow);
            await WaitFor(() => Painted(activeA), "The first catalog did not repaint its saved look.");
            Check(ReadExposure(activeA) == 1.25 && ReferenceEquals(Field(exportField.GetValue(null)!, "document"), catalogA)
                && ExportScope(activeA) == firstExportScope, "returning to the first catalog restores its exact look and export route");
            var first = await ExportApprovedCatalogLook(Field(activeA, "opticalPreview")!, exportField.GetValue(null)!,
                catalogA, firstWindow, "A", variant, confirm: true);
            var activeB = await Activate(catalogB, secondWindow);
            await WaitFor(() => Painted(activeB), "The second catalog did not repaint its saved look.");
            Check(ReadExposure(activeB) == -.75 && ReferenceEquals(Field(exportField.GetValue(null)!, "document"), catalogB)
                && ExportScope(activeB) == secondExportScope, "returning to the second catalog restores its exact look and export route");
            var second = await ExportApprovedCatalogLook(Field(activeB, "opticalPreview")!, exportField.GetValue(null)!,
                catalogB, secondWindow, "B", variant, confirm: false);
            Check(first.Job != second.Job && first.Size == second.Size && first.Icc == second.Icc,
                "both native commands write separate jobs at the same high-depth recipe size and ICC");
            var difference = Difference(first.Frame, second.Frame);
            Check(difference.Mean >= .01 && difference.ChangedFraction >= .05,
                "the two catalog-specific film looks make a visible difference in the delivered RGB pixels");
            Check(File.ReadAllBytes(lookPath).SequenceEqual(savedA) && File.ReadAllBytes(pathB).SequenceEqual(savedB)
                && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(first.Path))) == first.Digest
                && ExportScope(activeB) == secondExportScope,
                "exporting from the second window preserves the first TIFF and both durable looks");

            File.WriteAllText(Path.Combine(folder, "approved-catalogs-result.json"), JsonSerializer.Serialize(new
            {
                variant, firstExposure = 1.25, secondExposure = -.75,
                firstLook = Path.GetRelativePath(folder, lookPath), secondLook = Path.GetRelativePath(folder, pathB),
                firstExport = Path.GetRelativePath(folder, firstExportScope), secondExport = Path.GetRelativePath(folder, secondExportScope),
                difference,
                outputs = new[] { first, second }.Select(output => new
                {
                    path = Path.GetRelativePath(folder, output.Path), output.Digest, output.Job, output.Icc,
                    width = output.Size.Width, height = output.Size.Height,
                }),
            }, new JsonSerializerOptions { WriteIndented = true }));

            async Task<object> Activate(object catalog, Forms.Form form)
            {
                if (!form.Visible) form.Show();
                form.BringToFront();
                form.Activate();
                _ = Call(manager, "SetActiveDocument", catalog);
                object? currentPanel = null;
                await WaitFor(() => ReferenceEquals(Active(), catalog) && hookField.GetValue(null) is { } current
                    && ReferenceEquals(Prop(current, "Document"), catalog)
                    && (currentPanel = Field(current, "panel")) is not null
                    && Prop(currentPanel, "StocksReady") is true && Equals(Prop(currentPanel, "DisplayedVariant"), variant)
                    && Prop(currentPanel, "ExportBridgeStatus")?.ToString() == "Connected",
                    "The requested approved window did not attach an independent panel.");
                return currentPanel!;
            }

            static double ReadExposure(object lookPanel) => (double)Prop(Field(lookPanel, "exposure")!, "Value")!;
            static bool Painted(object lookPanel) => Prop(Field(Field(lookPanel, "opticalPreview")!, "viewer")!, "HasPainted") is true;
            static string ExportScope(object lookPanel) => (string)Prop(
                Field(Field(lookPanel, "opticalPreview")!, "exportJobs")!, "BatchPath")!;
        }

        async Task VerifyInactiveViewer(object catalogB, Forms.Form secondWindow)
        {
            var original = MainForm(catalogA) ?? throw new InvalidOperationException("The approved Viewer form is missing.");
            var session = Field(spatial, "renderSession")!;
            var budget = assembly.GetType("ViewerCacheBudget", true)!.GetProperty("Shared", Flags)!.GetValue(null)!;
            long OptionalBytes() => (long)Prop(budget, "RetainedBytes")!;
            bool PaintedSettled() => ReferenceEquals(Active(), catalogA) && Prop(viewer, "HasPainted") is true
                && Field(spatial, "frameCurrent") is true && Prop(session, "Pending") is null;
            void Activate(object document, Forms.Form mainForm)
            {
                if (!mainForm.Visible) mainForm.Show();
                mainForm.BringToFront();
                mainForm.Activate();
                _ = Call(manager, "SetActiveDocument", document);
            }

            picker.SelectedItem = picker.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "native");
            await WaitFor(() => PaintedSettled() && Prop(session, "SourceSize") is "native",
                "The first catalog did not settle its native-resolution frame.");
            var sample = CaptureViewerBuffers(spatial, session);
            var optionalBefore = OptionalBytes();
            using var originalWorker = Process.GetProcessById(sample.Worker);
            Check(sample.InputBytes >= 24_000_000L * 16 && sample.DisplayBytes >= 24_000_000L * 4,
                "the inactive retention probe starts with a 24 MP or larger native high-depth frame");

            Activate(catalogB, secondWindow);
            await WaitFor(() => ReferenceEquals(Active(), catalogB) && Field(spatial, "selectionUnavailable") is true,
                "The Viewer did not observe the inactive catalog.");
            Check(Prop(viewer, "HasPainted") is false && MatchesViewerBuffers(spatial, session, sample)
                && !originalWorker.HasExited, "a brief transition hides the overlay and keeps the settled frame and worker warm");
            Activate(catalogA, original);
            await WaitFor(PaintedSettled, "A quick catalog switch did not restore the Viewer.");
            Check(MatchesViewerBuffers(spatial, session, sample) && !originalWorker.HasExited,
                "a quick return reattaches the same bitmap and developed source without restarting the worker");

            Activate(catalogB, secondWindow);
            await WaitFor(() => ReferenceEquals(Active(), catalogB) && Field(spatial, "viewerFrame") is null
                && Prop(session, "Source") is null && Prop(session, "Pending") is null && Prop(session, "PendingDraft") is null
                && Prop(session, "Renderer") is null && Prop(session, "DraftRenderer") is null && originalWorker.HasExited,
                "A sustained inactive period retained a native frame or worker.");
            Check(Prop(viewer, "HasPainted") is false && OptionalBytes() == 0,
                "inactive cleanup drains both renderer slots and all optional pixels with no inactive paint");
            await Task.Yield();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Check(!sample.Input.IsAlive && !sample.Display.IsAlive,
                "the retired native float buffer and display bitmap are collectible while both catalogs are still open");

            var log = Path.Combine(folder, "panel.log");
            string? LatestPaint() => File.ReadLines(log).LastOrDefault(line => line.Contains("viewer.performance.v1", StringComparison.Ordinal));
            var activePaint = LatestPaint();
            Activate(catalogA, original);
            await WaitFor(() => ReferenceEquals(Active(), catalogA) && Field(spatial, "viewerFrame") is BitmapSource
                && Prop(session, "Pending") is null && LatestPaint() is { } repaint && repaint != activePaint,
                "A cold catalog return did not develop and paint a fresh frame.");
            var restored = CaptureViewerBuffers(spatial, session);
            File.WriteAllText(Path.Combine(folder, "inactive-viewer-residency.json"), JsonSerializer.Serialize(new
            {
                sample.InputBytes, sample.DisplayBytes, optionalBefore, beforeDigest = sample.Digest, afterDigest = restored.Digest,
                beforeSource = sample.SourceDigest, afterSource = restored.SourceDigest,
                retiredWorker = sample.Worker, restartedWorker = restored.Worker,
            }));
            Check(restored.Worker != sample.Worker && restored.Variant == sample.Variant
                && restored.InputBytes == sample.InputBytes && restored.DisplayBytes == sample.DisplayBytes
                && File.ReadAllBytes(lookPath).SequenceEqual(savedA),
                "a cold return restarts the worker and repaints the original variant with its saved look");
        }

        async Task CloseFirstForm(object catalogB, Forms.Form secondWindow)
        {
            _ = Call(manager, "SetActiveDocument", catalogB);
            secondWindow.BringToFront();
            secondWindow.Activate();
            await WaitFor(() => ReferenceEquals(Active(), catalogB), "The second document was not active for approved-window teardown.");
            ((Forms.Form)firstWindow).Close();
        }

        async Task CloseWithAcceptedExport(object catalogB, Forms.Form secondWindow)
        {
            var native = assembly.GetType("HostImageSource", true)!;
            var entered = (ManualResetEventSlim)native.GetField("DevelopmentLeaseEntered", Flags)!.GetValue(null)!;
            var release = (ManualResetEventSlim)native.GetField("DevelopmentLeaseContinue", Flags)!.GetValue(null)!;
            var slot = (SemaphoreSlim)native.GetField("SchedulerSlot", Flags)!.GetValue(null)!;
            var armed = native.GetField("developmentLeaseArmed", Flags)!;
            var destination = Path.Combine(folder, "approved-window-close.tif");
            byte[] prior = { 16, 4, 6, 24, 14 };
            File.WriteAllBytes(destination, prior);
            entered.Reset();
            release.Reset();
            Task<bool> export;
            try
            {
                armed.SetValue(null, 1);
                export = (Task<bool>)Call(spatial, "ExportWithDestinationAsync", true, null,
                    (Func<SaveFileDialog, Window?, string?>)((_, _) => destination))!;
                await WaitFor(() => entered.IsSet || export.IsCompleted, "The accepted export never reached native bitmap development.");
                var operation = Field(spatial, "exportWork");
                var receipt = Call(Field(spatial, "exportJobs")!, "ReadLatest");
                Check(entered.IsSet && !export.IsCompleted && slot.CurrentCount == 0 && operation is not null
                    && receipt is not null && Equals(Prop(receipt, "Destination"), destination)
                    && Prop(receipt, "Stage")?.ToString() == "DevelopingSource",
                    "the active approved window has an accepted export paused after native bitmap processing");
                var token = (CancellationToken)Prop(operation!, "Token")!;
                await CloseFirstForm(catalogB, secondWindow);
                Check(token.IsCancellationRequested && slot.CurrentCount == 0 && Field(spatial, "disposed") is true,
                    "physical native form close cancels the accepted export while the running bitmap callback still owns its slot");
            }
            finally
            {
                armed.SetValue(null, 0);
                release.Set();
            }
            Check(!await export.WaitAsync(TimeSpan.FromSeconds(12)), "the accepted export stops when its native form closes");
            await WaitFor(() => slot.CurrentCount == 1, "The native development slot remained busy after form close.");
            var canceled = Call(Field(spatial, "exportJobs")!, "ReadLatest")!;
            Check(Prop(canceled, "Stage")?.ToString() == "Canceled" && Equals(Prop(canceled, "Destination"), destination)
                && File.ReadAllBytes(destination).SequenceEqual(prior) && !Directory.EnumerateFiles(folder, ".spektra-*.tmp").Any(),
                "the canceled native export preserves the prior destination and leaves no staging file");
        }

        async Task SwitchDuringLateDevelopment(object catalogB, Forms.Form secondWindow)
        {
            var native = assembly.GetType("HostImageSource", true)!;
            var entered = (ManualResetEventSlim)native.GetField("DevelopmentLeaseEntered", Flags)!.GetValue(null)!;
            var release = (ManualResetEventSlim)native.GetField("DevelopmentLeaseContinue", Flags)!.GetValue(null)!;
            var slot = (SemaphoreSlim)native.GetField("SchedulerSlot", Flags)!.GetValue(null)!;
            var armed = native.GetField("developmentLeaseArmed", Flags)!;
            var draft = (ComboBox)Field(spatial, "dragPreviewSize")!;
            draft.SelectedItem = draft.ItemsSource.Cast<object>().Single(item => Prop(item, "LongEdge") is 0);
            await WaitFor(() => Field(spatial, "frameCurrent") is true && Field(spatial, "pending") is null
                && Field(spatial, "pendingDraft") is null && slot.CurrentCount == 1,
                "The original catalog did not finish its previous Viewer work.");
            var oldSource = Field(spatial, "source");
            entered.Reset();
            release.Reset();
            try
            {
                armed.SetValue(null, 1);
                picker.SelectedItem = picker.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "900");
                await WaitFor(() => entered.IsSet, "The actual native callback did not enter its disposable pause.");
                _ = Call(manager, "SetActiveDocument", catalogB);
                secondWindow.Activate();
                await WaitFor(() => ReferenceEquals(Active(), catalogB), "The second catalog did not become active during development.");
                Check(slot.CurrentCount == 0 && Prop(viewer, "HasPainted") is false
                    && Prop(panel, "IsSpektraExportActive") is false,
                    "the late callback is still owned by the inactive catalog and cannot paint its other window");
            }
            finally { release.Set(); }
            await WaitFor(() => slot.CurrentCount == 1 && Field(spatial, "pending") is null,
                "The late native callback did not settle after switching catalogs.");
            var after = Field(spatial, "source");
            Check(ReferenceEquals(Active(), catalogB) && (after is null || ReferenceEquals(after, oldSource))
                && Prop(viewer, "HasPainted") is false && Field(spatial, "frameCurrent") is false,
                "the late source from the inactive catalog never enters or paints the current window");
        }
    }

    private static async Task<CatalogLookExport> ExportApprovedCatalogLook(object spatial, object bridge,
        object document, object window, string label, Guid variant, bool confirm)
    {
        var recipeNames = ((IEnumerable)Prop(document, "OutputRecipes")!).Cast<string>().ToArray();
        var manager = ((Delegate)Field(bridge, "destinations")!).DynamicInvoke()!;
        var selected = manager.GetType().GetProperty("SelectedDestination", Flags)!;
        var previousRecipe = selected.GetValue(manager);
        var root = Directory.CreateDirectory(Path.Combine(folder, label, "Native Export")).FullName;
        var path = Path.Combine(root, "Catalog look.tif");
        var journal = Field(spatial, "exportJobs")!;
        Check(Call(journal, "ReadLatest") is null, $"catalog {label} begins with an independent empty export journal");
        var program = window.GetType().Assembly.GetType("P1.C1.Program", true)!;
        var fixtureName = File.ReadAllText(Path.Combine(folder, "catalog-export-recipe.txt"));
        var library = program.GetProperty("DestinationManager", Flags)!.GetValue(null)!;
        var recipe = Call(library, "GetDestinationByName", fixtureName)
            ?? throw new InvalidOperationException("Capture One did not load the isolated test export recipe.");
        var profiles = program.GetProperty("ColorProfileLibrary", Flags)!.GetValue(null)!;
        var profile = (string)Prop(profiles, "SRGBProfilePath")!;
        var icc = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(profile)));

        try
        {
            Call(document, "ResetOutputRecipes", (object)new[] { fixtureName });
            selected.SetValue(manager, recipe);
            Check(ReferenceEquals(recipe, selected.GetValue(manager)), $"catalog {label} selected the isolated native recipe");
            Choose("FileType", "Tiff");
            Set("TiffBits", 16);
            Choose("TiffCompression", "LZW");
            Choose("DestinationRootFolder", "CustomPath");
            Set("DestinationCustomRootFolder", root);
            Set("DestinationSubFolder", "");
            Set("DestinationFilename", "Catalog look");
            Choose("FileOverwriteAction", "Rename");
            Choose("CropExportMethod", "Default");
            Choose("WatermarkType", "None");
            Choose("SharpeningOutputControl", "LensAndSharpening");
            Set("IncludeAnnotations", false);
            Set("IncludeOverlay", false);
            Set("IncludeGuides", false);
            Choose("ScaleType", "LongEdge");
            Choose("ScaleUnit", "Pixel");
            Set("ScaleLongEdge", Convert.ChangeType(960, Property("ScaleLongEdge").PropertyType, System.Globalization.CultureInfo.InvariantCulture));
            Set("ColorProfilePath", profile);

            var imageSource = spatial.GetType().Assembly.GetType("HostImageSource", true)!;
            var activeRecipe = imageSource.GetMethod("ActiveRecipe", Flags)!.Invoke(null, new[] { window })!;
            Check(Math.Max((int)Prop(activeRecipe, "Width")!, (int)Prop(activeRecipe, "Height")!) == 960,
                $"catalog {label} uses the bounded native 960 px TIFF recipe");
            var command = Field(Field(bridge, confirm ? "normal" : "previous")!, "command")!;
            if (confirm)
                ShowNativeExportDialog(bridge, window, command, () =>
                {
                    if (Prop(bridge, "Dialog") is not Window { IsVisible: true } owner
                        || owner.DataContext is not { } model || Prop(model, "ExportCommand") is not ICommand execute
                        || !execute.CanExecute(null))
                        return false;
                    execute.Execute(null);
                    return true;
                });
            else
                ExecuteNativeExportCommand(command);

            var started = Stopwatch.GetTimestamp();
            object? receipt;
            while ((receipt = Call(journal, "ReadLatest")) is null || Prop(receipt, "Finished") is not true)
            {
                if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(30))
                    throw new TimeoutException($"Catalog {label} did not finish its native export.");
                await Task.Delay(50);
            }
            Check(Prop(receipt, "Stage")?.ToString() == "Completed" && Equals(Prop(receipt, "VariantId"), variant)
                && Equals(Prop(receipt, "Destination"), path), $"catalog {label} journals its own native TIFF: " + Prop(receipt, "Error"));
            var job = (Guid)Prop(receipt, "JobId")!;
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad).Frames.Single();
            Check(frame.Format == PixelFormats.Rgb48 && frame.ColorContexts is { Count: 1 }
                && Math.Max(frame.PixelWidth, frame.PixelHeight) == 960, $"catalog {label} delivered a bounded RGB16 file");
            using var embeddedProfile = frame.ColorContexts![0].OpenProfileStream();
            Check(Convert.ToHexString(SHA256.HashData(embeddedProfile)) == icc, $"catalog {label} embedded the actual recipe ICC");
            stream.Position = 0;
            return new(path, job, Convert.ToHexString(SHA256.HashData(stream)), icc, frame);
        }
        finally
        {
            Call(document, "ResetOutputRecipes", (object)recipeNames);
            selected.SetValue(manager, previousRecipe);
        }

        PropertyInfo Property(string name) => recipe.GetType().GetProperty(name, Flags)!;
        void Set(string name, object value) => Property(name).SetValue(recipe, value);
        void Choose(string name, string value) => Set(name, Enum.Parse(Property(name).PropertyType, value));
    }

    private sealed record CatalogLookExport(string Path, Guid Job, string Digest, string Icc, BitmapFrame Frame)
    {
        internal (int Width, int Height) Size => (Frame.PixelWidth, Frame.PixelHeight);
    }

    private sealed record InactiveViewerBuffers(WeakReference Input, WeakReference Display, long InputBytes, long DisplayBytes,
        int Worker, Guid Variant, string SourceDigest, string Digest);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static InactiveViewerBuffers CaptureViewerBuffers(object spatial, object session)
    {
        var source = Prop(session, "Source")!;
        var input = (byte[])Prop(source, "FloatBytes")!;
        var bitmap = (BitmapSource)Field(spatial, "viewerFrame")!;
        var renderer = Prop(session, "Renderer")!;
        var process = (Process)Field(renderer, "process")!;
        var identity = Prop(Prop(source, "Description")!, "Source")!;
        var inputWidth = (int)Prop(source, "Width")!;
        var inputHeight = (int)Prop(source, "Height")!;
        const int size = 32;
        var bytes = new byte[3 * size * size * 4];
        using var sourceDigest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var index = 0; index < 3; index++)
        {
            var x = (bitmap.PixelWidth - size) * (index + 1) / 4;
            var y = (bitmap.PixelHeight - size) * (3 - index) / 4;
            bitmap.CopyPixels(new Int32Rect(x, y, size, size), bytes, size * 4, index * size * size * 4);
            var inputX = (inputWidth - size) * (index + 1) / 4;
            var inputY = (inputHeight - size) * (3 - index) / 4;
            for (var row = 0; row < size; row++)
                sourceDigest.AppendData(input.AsSpan(((inputY + row) * inputWidth + inputX) * 16, size * 16));
        }
        return new(new WeakReference(input), new WeakReference(bitmap), input.LongLength,
            (long)bitmap.PixelWidth * bitmap.PixelHeight * 4, process.Id, (Guid)Prop(identity, "VariantId")!,
            Convert.ToHexString(sourceDigest.GetHashAndReset()), Convert.ToHexString(SHA256.HashData(bytes)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool MatchesViewerBuffers(object spatial, object session, InactiveViewerBuffers expected) =>
        Prop(session, "Source") is { } source && ReferenceEquals(expected.Input.Target, Prop(source, "FloatBytes"))
        && ReferenceEquals(expected.Display.Target, Field(spatial, "viewerFrame"));
}
