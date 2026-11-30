using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static partial class StartupHook
{
    private static async Task TestNativeViewerTools(object panel, object spatial, Type hook)
    {
        Check(File.Exists(Path.Combine(folder, "Capture One user.config.before-proofing")),
            "the fixture has a verified backup of native Viewer preferences");
        var app = AppDomain.CurrentDomain.GetAssemblies().Single(assembly => assembly.GetName().Name == "CaptureOne");
        var settingsType = app.GetType("P1.C1.ApplicationSettings", true)!;
        var settings = settingsType.GetProperty("Default", Flags)!.GetValue(null)!;
        var switches = new[] { "IsProofingRecipeSettings", "FocusMaskEnabled", "ExposureWarning", "AnnotationsShowAlways" }
            .Select(name => settingsType.GetProperty(name, Flags)!)
            .ToDictionary(member => member.Name, member => (Member: member, Value: member.GetValue(settings)));
        var managerType = app.GetType("P1.C1.Components.CursorTools.CursorToolManager", true)!;
        var manager = managerType.GetProperty("Default", Flags)!.GetValue(null)!;
        var cursor = managerType.GetProperty("Selected", Flags)!;
        var oldCursor = cursor.GetValue(manager);
        var master = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var oldMaster = master.IsChecked;
        var viewer = Field(spatial, "viewer")!;
        var phase = File.ReadAllText(Path.Combine(folder, "phase.txt"));
        var modes = new List<object>();
        object CurrentAttachment() => Field(viewer, "attachment")!;
        void Choose(string name) => cursor.SetValue(manager, Enum.Parse(cursor.PropertyType, name));
        void SetOption(string name, bool value) => switches[name].Member.SetValue(settings, value);
        bool FilmPainted() => Prop(viewer, "HasPainted") is true && Field(spatial, "frameCurrent") is true
            && ImageLayers((Visual)Prop(CurrentAttachment(), "Painter")!).Any(image => ReferenceEquals(image, Field(spatial, "viewerFrame")));
        try
        {
            SetOption("IsProofingRecipeSettings", false);
            SetOption("FocusMaskEnabled", false);
            SetOption("ExposureWarning", false);
            SetOption("AnnotationsShowAlways", true);
            Choose("Select");
            master.IsChecked = true;
            await Wait(FilmPainted, "the native Viewer records the settled film image");
            var view = Prop(CurrentAttachment(), "View")!;
            var painter = (Visual)Prop(CurrentAttachment(), "Painter")!;
            var native = ((IEnumerable)Call(view, "GetLayersForWPFOnPaint")!).Cast<object>().ToArray();
            Check(native is [var preview, var film, ..] && preview.GetType().Name == "PreviewAndImageLayer"
                && film.GetType().Name == "NativeViewerFilmLayer",
                "the host paints film directly after its photo and before its own editing layers");
            var allPaint = ((IEnumerable)Prop(view, "AllLayersPaintOrdered")!).Cast<object>().ToArray();
            var mouse = ((IEnumerable)Prop(view, "ActiveLayersMouseOrdered")!).Cast<object>().ToArray();
            Check(mouse.All(layer => layer.GetType().Name != "NativeViewerFilmLayer"),
                "the film layer never enters native mouse or stylus dispatch");
            modes.Add(new { mode = "select", paint = allPaint.Select(layer => layer.GetType().Name), mouse = mouse.Select(layer => layer.GetType().Name) });

            var variant = Prop(view, "Variant")!;
            var dimensions = (System.Drawing.Size)Prop(Prop(variant, "CoreImage")!, "ImageDimensions")!;
            var crop = variant.GetType().GetProperty("CropRawUnconstrained", Flags)!;
            var originalCrop = crop.GetValue(variant);
            try
            {
                crop.SetValue(variant, Activator.CreateInstance(crop.PropertyType,
                    new System.Drawing.PointF(dimensions.Width * .44f, dimensions.Height * .53f),
                    new System.Drawing.SizeF(dimensions.Width * .55f, dimensions.Height * .65f)));
                Choose("Crop");
                await Wait(() => FilmPainted() && Active("CropLayer"), "native Crop handles stay active with the film visible underneath");
                await Wait(() => GeometryAfterFilm(painter, Field(spatial, "viewerFrame")),
                    "the real native drawing contains crop geometry after the film pixels");
                SavePicture("crop", painter);
            }
            finally { crop.SetValue(variant, originalCrop); }

            Choose("AnnotationsPen");
            var original = Prop(variant, "Annotations")!;
            try
            {
                var fixture = Activator.CreateInstance(original.GetType())!;
                var lines = original.GetType().GetField("Lines", Flags)!;
                var strokes = (IList)Activator.CreateInstance(lines.FieldType)!;
                strokes.Add(Activator.CreateInstance(lines.FieldType.GetGenericArguments()[0],
                    Color.FromArgb(255, 230, 65, 15), dimensions.Width * .02f, new List<Point>
                    {
                        new(dimensions.Width * .28, dimensions.Height * .36),
                        new(dimensions.Width * .53, dimensions.Height * .42),
                        new(dimensions.Width * .68, dimensions.Height * .55),
                    }));
                lines.SetValue(fixture, strokes);
                Call(variant, "SetAnnotations", fixture);
                var annotations = allPaint.Single(layer => layer.GetType().Name == "AnnotationsLayer");
                var canvas = (FrameworkElement)Prop(annotations, "AnnotationsInkCanvas")!;
                await Wait(() => FilmPainted() && Active("AnnotationsLayer") && canvas.IsVisible,
                    "the native annotation canvas stays visible and interactive above the film preview");
                Check(Prop(variant, "HasAnnotations") is true, "Capture One's variant owns the annotated stroke");
                SavePicture("annotations", painter);
            }
            finally { Call(variant, "SetAnnotations", original); }

            Choose("Select");
            var program = app.GetType("P1.C1.Program", true)!;
            var focus = program.GetProperty("FocusMaskManager", Flags)!.GetValue(null)!;
            Call(focus, "ToggleFocusMask");
            await Wait(() => NativeImage("focus mask"), "native Focus Mask temporarily takes over the Viewer");
            Call(focus, "ToggleFocusMask");
            await Wait(FilmPainted, "turning off Focus Mask restores the settled film automatically");
            SetOption("ExposureWarning", true);
            await Wait(() => NativeImage("exposure warning"), "native exposure warnings show the current Capture One image");
            SetOption("ExposureWarning", false);
            await Wait(FilmPainted, "turning off the exposure warning restores the film automatically");

            var layers = Prop(variant, "LocalAdjustmentsLayers")!;
            var core = AppDomain.CurrentDomain.GetAssemblies().Single(assembly => assembly.GetName().Name == "P1.C1.Core");
            var layer = AddFixtureAdjustmentLayer(core.GetType("P1.C1.Core.ICoreVariant", true)!, variant, layers);
            var mask = view.GetType().GetProperty("ShowLocalAdjustmentsMask", Flags)!;
            var oldMask = mask.GetValue(view);
            try
            {
                Choose("LocalAdjustmentsBrush");
                Call(layer, "FillMaskNoUndo", variant);
                mask.SetValue(view, Enum.Parse(mask.PropertyType, "Show"));
                await Wait(() => Active("BrushedLocalAdjustmentLayer") && NativeImage("layer mask"),
                    "the native brush keeps input and the visible layer mask uses its Capture One image");
                SavePicture("brush-mask", painter);
            }
            finally
            {
                Choose("Select");
                Call(layers, "RemoveNoUndo", layer);
                mask.SetValue(view, oldMask);
            }
            await Wait(FilmPainted, "hiding the native layer mask restores the film automatically");
            master.IsChecked = false;
            await Wait(() => !((IEnumerable)Prop(view, "AllLayersPaintOrdered")!).Cast<object>()
                .Any(layer => layer.GetType().Name == "NativeViewerFilmLayer"),
                "master off removes the film layer from the native Viewer");
            master.IsChecked = true;
            await Wait(FilmPainted, "master on reattaches a working film layer");
            Check(((IEnumerable)Prop(view, "AllLayersPaintOrdered")!).Cast<object>()
                .Count(layer => layer.GetType().Name == "NativeViewerFilmLayer") == 1,
                "reattachment leaves exactly one native film layer");
            await TestViewerHistogram(hook, spatial, phase == "restart");
            await TestProofing(panel, spatial, editWhileProofing: true);
            File.WriteAllText(Path.Combine(folder, phase + "-native-viewer-layers.json"),
                JsonSerializer.Serialize(modes, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.Combine(folder, phase + ".passed"), $"PASS {checks} native Viewer tool assertions");

            bool Active(string type) => ((IEnumerable)Prop(view, "ActiveLayersMouseOrdered")!).Cast<object>()
                .Any(layer => layer.GetType().Name == type);
            bool NativeImage(string reason) => Prop(viewer, "HasPainted") is false
                && (Prop(viewer, "UnavailableReason") as string)?.Contains(reason, StringComparison.OrdinalIgnoreCase) == true
                && ImageLayers(painter).Any() && !ImageLayers(painter).Any(image => ReferenceEquals(image, Field(spatial, "viewerFrame")));
        }
        finally
        {
            cursor.SetValue(manager, oldCursor);
            foreach (var (member, value) in switches.Values) member.SetValue(settings, value);
            master.IsChecked = oldMaster;
        }

        async Task Wait(Func<bool> ready, string message)
        {
            var started = Stopwatch.GetTimestamp();
            while (!ready() && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(14))
                await Task.Delay(75);
            Check(ready(), message);
        }

        void SavePicture(string name, Visual painter)
        {
            var size = ((FrameworkElement)painter).RenderSize;
            var image = new RenderTargetBitmap((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height), 96, 96, PixelFormats.Pbgra32);
            image.Render(painter);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = File.Create(Path.Combine(folder, phase + "-" + name + ".png"));
            encoder.Save(output);
        }
    }

    private static bool GeometryAfterFilm(Visual painter, object? frame)
    {
        var seen = false;
        return VisitVisual(painter);
        bool VisitVisual(Visual visual)
        {
            if (Visit(VisualTreeHelper.GetDrawing(visual))) return true;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
                if (VisualTreeHelper.GetChild(visual, i) is Visual child && VisitVisual(child)) return true;
            return false;
        }
        bool Visit(Drawing? item)
        {
            if (item is DrawingGroup group) return group.Children.Any(Visit);
            if (item is ImageDrawing image && ReferenceEquals(LayerInput(image.ImageSource), frame)) seen = true;
            return seen && item is GeometryDrawing;
        }
    }
}
