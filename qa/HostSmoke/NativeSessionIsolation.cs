using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

public static partial class StartupHook
{
    private static async Task TestNativeSessionIsolation(Assembly assembly, object manager, MethodInfo open, Type access,
        object catalog, Forms.Form catalogForm, object panel, object viewer, string lookPath, byte[] saved, string sessionPath)
    {
        var sessionDirectory = Path.Combine(folder, "Session");
        Check(Path.GetDirectoryName(sessionPath) == sessionDirectory && Path.GetExtension(sessionPath) == ".cosessiondb"
            && !Directory.Exists(sessionDirectory), "session fixture is a new private directory");
        Directory.CreateDirectory(sessionDirectory);
        var hostProfile = assembly.GetType("HostProfile", true)!;
        var catalogRaw = (string)Prop(hostProfile.GetMethod("CaptureTarget", Flags)!.Invoke(null, new object[] { catalogForm })!, "SourcePath")!;
        string Digest(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        var sourceHash = Digest(catalogRaw);
        var restoreTool = Path.Combine(folder, "session-restore-tool.txt");
        var qualifyRestore = File.Exists(restoreTool);
        const float testExposure = .75f;
        var dialogType = open.GetParameters()[3].ParameterType;
        var dialog = Activator.CreateInstance(dialogType, nonPublic: true)!;
        void Set(string name, object value) => dialogType.GetField(name, Flags)!.SetValue(dialog, value);
        Set("Path", sessionPath);
        Set("DocumentType", Enum.Parse(dialogType.GetField("DocumentType", Flags)!.FieldType, "Session"));
        Set("CaptureDirectoryName", "Capture");
        Set("SelectsDirectoryName", "Selects");
        Set("OutputDirectoryName", "Output");
        Set("TrashDirectoryName", "Trash");
        Set("CaptureNaming", "Fixture");
        Set("ShareFolderOnline", false);
        object[] Sessions() => ((IEnumerable)Call(manager, "GetOpenSessionDocuments")!).Cast<object>().ToArray();
        bool Matches(object document) => string.Equals((string)Prop(document, "Path")!, sessionPath, StringComparison.OrdinalIgnoreCase);
        Forms.Form? MainForm(object document) => (Forms.Form?)access.GetMethod("MainForm", Flags)!.Invoke(null, new[] { document });
        IDisposable PopulateCapture(object session, out Func<object[]> variants)
        {
            var contract = session.GetType().GetInterface("P1.C1.Core.ModelEntities.ISessionDocument")!;
            var capture = contract.GetProperty("CaptureFolderCollection")!.GetValue(session)!;
            var core = contract.Assembly;
            var folderInfo = core.GetType("P1.C1.Core.ModelEntities.IFolderCollection", true)!
                .GetProperty("Folder")!.GetValue(capture)!;
            contract.GetMethod("SelectFolder")!.Invoke(session, new[] { folderInfo, (object)0, null, true });
            var list = core.GetType("P1.C1.Core.ModelEntities.ISimpleCollection", true)!.GetMethod("GetAllFilteredAndVisibleVariants")!;
            variants = () => ((IEnumerable)list.Invoke(capture, null)!).Cast<object>().ToArray();
            return (IDisposable)core.GetType("P1.C1.Core.ModelEntities.ICollection", true)!
                .GetMethod("RequestPopulateContents")!.Invoke(capture, null)!;
        }
        PropertyInfo ExposureOnCopiedRaw(object variant, string expectedPath)
        {
            var contract = variant.GetType().GetInterface("P1.C1.Core.ICoreVariant")!;
            var image = contract.GetProperty("CoreImage")!.GetValue(variant)!;
            var path = (string)Prop(image, "FullpathFilename")!;
            if (!string.Equals(Path.GetFullPath(path), expectedPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The native Session variant does not point to the disposable RAW.");
            return contract.GetProperty("Exposure")!;
        }
        async Task WaitFor(Func<bool> predicate, string message)
        {
            var started = Stopwatch.GetTimestamp();
            while (!predicate())
            {
                if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(20)) throw new TimeoutException(message);
                await Task.Delay(75);
            }
        }
        try
        {
            var result = open.Invoke(null, new[] { sessionPath, null, (object)true, dialog, false, true, null });
            File.AppendAllText(Path.Combine(folder, "host-smoke.log"), $"Native session creation result {result}.{Environment.NewLine}");
            await WaitFor(() => Sessions().Any(Matches), "Capture One did not create the disposable session.");
            var session = Sessions().Single(Matches);
            await WaitFor(() => MainForm(session) is { IsHandleCreated: true }, "The native session did not get a separate form.");
            var sessionForm = MainForm(session)!;
            _ = Call(manager, "SetActiveDocument", session);
            sessionForm.Activate();
            await WaitFor(() => ReferenceEquals(Prop(manager, "ActiveDocument"), session), "The session did not become active.");
            var capturePath = Path.Combine(sessionDirectory, "Capture");
            Check(File.Exists(sessionPath) && Directory.Exists(capturePath) && !ReferenceEquals(sessionForm, catalogForm),
                "licensed Capture One created its real session database, Capture folder and separate form");
            Check(!new DirectoryInfo(capturePath).Attributes.HasFlag(FileAttributes.ReparsePoint),
                "the native Capture directory is inside the disposable session");
            Check(Prop(viewer, "HasPainted") is false && Prop(panel, "IsSpektraExportActive") is false,
                "an unapproved session does not use the catalog's live film pixels or Export");
            using var contents = PopulateCapture(session, out var variants);
            var before = variants().Length;
            var rawDestination = Path.Combine(capturePath, "Capture arrival" + Path.GetExtension(catalogRaw));
            var incoming = Path.Combine(sessionDirectory, "incoming-raw.tmp");
            File.Copy(catalogRaw, incoming);
            File.Move(incoming, rawDestination);
            await WaitFor(() => variants().Length > before, "The native session collection did not register the new Capture folder RAW.");
            Check(Digest(rawDestination) == sourceHash && Digest(catalogRaw) == sourceHash,
                "the real session observes a newly arrived RAW while both original and copied bytes remain intact");
            Check(Prop(viewer, "HasPainted") is false && Prop(panel, "IsSpektraExportActive") is false
                && File.ReadAllBytes(lookPath).SequenceEqual(saved) && Directory.EnumerateDirectories(Path.Combine(folder, "Variant looks")).Count() == 1,
                "a native session Capture folder arrival neither reads nor writes the approved catalog look");
            if (qualifyRestore)
            {
                var variant = variants().Single();
                var exposure = ExposureOnCopiedRaw(variant, rawDestination);
                Check(!Equals(exposure.GetValue(variant), testExposure), "the new Session has a distinct baseline exposure");
                exposure.SetValue(variant, testExposure);
                Check(Equals(exposure.GetValue(variant), testExposure), "Capture One accepted the native Session exposure edit");
            }
        }
        finally
        {
            if (Sessions().Any(Matches)) Call(manager, "CloseDocument", sessionPath);
            catalogForm.BringToFront();
            catalogForm.Activate();
            _ = Call(manager, "SetActiveDocument", catalog);
        }
        await WaitFor(() => !Sessions().Any(Matches) && ReferenceEquals(Prop(manager, "ActiveDocument"), catalog)
            && Prop(viewer, "HasPainted") is true, "Closing the session did not restore the exact catalog viewer.");
        Check(File.ReadAllBytes(lookPath).SequenceEqual(saved), "session teardown leaves the original catalog film pixels and settings available");
        if (!qualifyRestore) return;

        var restoredFolder = Path.Combine(folder, "Restored Session");
        var restoredPath = Path.Combine(restoredFolder, Path.GetFileName(sessionPath));
        var helper = File.ReadAllLines(restoreTool);
        var start = new ProcessStartInfo(helper[0])
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in new[] { helper[1], "--native-roundtrip", sessionDirectory, restoredFolder })
            start.ArgumentList.Add(arg);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var child = Process.Start(start) ?? throw new IOException("Could not start the Session backup check.");
        var output = child.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = child.StandardError.ReadToEndAsync(deadline.Token);
        try { await child.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            if (!child.HasExited) child.Kill();
            throw;
        }
        if (child.ExitCode != 0) throw new IOException("Session backup check: " + await error);
        using var proof = JsonDocument.Parse(await output);
        Check(proof.RootElement.GetProperty("nativeSettingsSha256").EnumerateObject().Any(),
            "the verified restored archive includes a genuine Capture One adjustment sidecar");
        bool Restored(object document) => string.Equals((string)Prop(document, "Path")!, restoredPath, StringComparison.OrdinalIgnoreCase);
        try
        {
            open.Invoke(null, new object?[] { restoredPath, null, false, null, false, true, null });
            await WaitFor(() => Sessions().Any(Restored), "Capture One did not reopen the restored Session.");
            var document = Sessions().Single(Restored);
            using var contents = PopulateCapture(document, out var variants);
            await WaitFor(() => variants().Length == 1, "The restored Capture folder did not load the original.");
            var variant = variants().Single();
            var rawPath = Path.Combine(restoredFolder, "Capture", "Capture arrival" + Path.GetExtension(catalogRaw));
            var value = ExposureOnCopiedRaw(variant, rawPath).GetValue(variant);
            Check(Equals(value, testExposure) && Digest(rawPath) == sourceHash && Digest(catalogRaw) == sourceHash,
                "licensed Capture One reopened the relocated RAW at the saved native exposure with both originals intact");
            File.WriteAllText(Path.Combine(folder, "native-session-restore.json"), JsonSerializer.Serialize(new
            {
                ExposureEv = value, RawSha256 = sourceHash, NativeSettings = proof.RootElement,
            }));
        }
        finally
        {
            if (Sessions().Any(Restored)) Call(manager, "CloseDocument", restoredPath);
            catalogForm.Activate();
            _ = Call(manager, "SetActiveDocument", catalog);
        }
        await WaitFor(() => !Sessions().Any(Restored) && Prop(viewer, "HasPainted") is true,
            "The catalog Viewer did not resume after closing the restored Session.");
        Check(File.ReadAllBytes(lookPath).SequenceEqual(saved), "restored Session verification preserves the approved catalog look");
    }
}
