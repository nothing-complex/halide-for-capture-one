using System;
using System.Drawing;
using System.Windows;
using System.Windows.Media;

internal readonly record struct ViewerGeometry(Rect Clip, Matrix Transform, double ProjectedLongEdge)
{
    internal static bool TryCreate(RectangleF clip, ReadOnlySpan<PointF> corners, int width, int height,
        out ViewerGeometry geometry)
    {
        geometry = default;
        if (corners.Length != 4 || width <= 0 || height <= 0
            || !float.IsFinite(clip.Left) || !float.IsFinite(clip.Top)
            || !float.IsFinite(clip.Right) || !float.IsFinite(clip.Bottom)
            || clip.Width <= 0 || clip.Height <= 0)
            return false;

        foreach (var point in corners)
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y))
                return false;

        var origin = corners[0];
        var x = new Vector((double)corners[1].X - origin.X, (double)corners[1].Y - origin.Y);
        var y = new Vector((double)corners[3].X - origin.X, (double)corners[3].Y - origin.Y);
        var expected = new System.Windows.Point(origin.X + x.X + y.X, origin.Y + x.Y + y.Y);
        // The native corners are single-precision physical pixels. Accept subpixel
        // rounding, but require the fourth corner to close the same parallelogram.
        var projectedLongEdge = Math.Max(x.Length, y.Length);
        var tolerance = Math.Max(0.5, projectedLongEdge * 0.00001);
        if (Math.Abs(expected.X - corners[2].X) > tolerance || Math.Abs(expected.Y - corners[2].Y) > tolerance)
            return false;

        // A frame with less than one column or row in the Viewer cannot be
        // displayed usefully. The area test also rejects near-collinear edges.
        var area = Math.Abs(Vector.CrossProduct(x, y));
        if (area < projectedLongEdge || area == 0)
            return false;

        var minX = Math.Min(Math.Min(corners[0].X, corners[1].X), Math.Min(corners[2].X, corners[3].X));
        var minY = Math.Min(Math.Min(corners[0].Y, corners[1].Y), Math.Min(corners[2].Y, corners[3].Y));
        var maxX = Math.Max(Math.Max(corners[0].X, corners[1].X), Math.Max(corners[2].X, corners[3].X));
        var maxY = Math.Max(Math.Max(corners[0].Y, corners[1].Y), Math.Max(corners[2].Y, corners[3].Y));
        if (maxX <= clip.Left || minX >= clip.Right || maxY <= clip.Top || minY >= clip.Bottom)
            return false;

        var matrix = new Matrix(x.X / width, x.Y / width, y.X / height, y.Y / height, origin.X, origin.Y);
        if (!matrix.HasInverse)
            return false;
        geometry = new ViewerGeometry(new Rect(clip.Left, clip.Top, clip.Width, clip.Height), matrix, projectedLongEdge);
        return true;
    }

    internal bool TryMapPixel(System.Windows.Point physical, int width, int height, out (int X, int Y) pixel)
    {
        pixel = default;
        if (!double.IsFinite(physical.X) || !double.IsFinite(physical.Y)
            || physical.X < Clip.Left || physical.X >= Clip.Right || physical.Y < Clip.Top || physical.Y >= Clip.Bottom)
            return false;
        var inverse = Transform;
        if (!inverse.HasInverse)
            return false;
        inverse.Invert();
        var source = inverse.Transform(physical);
        // Inverting a rotated or sheared transform can move an exact edge by
        // a few floating-point bits. Keep the source rectangle half open.
        const double edgeTolerance = 1e-8;
        if (!double.IsFinite(source.X) || !double.IsFinite(source.Y)
            || source.X < -edgeTolerance || source.X >= width - edgeTolerance
            || source.Y < -edgeTolerance || source.Y >= height - edgeTolerance)
            return false;
        pixel = ((int)Math.Max(0, source.X), (int)Math.Max(0, source.Y));
        return true;
    }

    internal bool TryGetSourceBounds(int width, int height, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        var inverse = Transform;
        if (width < 1 || height < 1 || !inverse.HasInverse)
            return false;
        inverse.Invert();
        var visible = Rect.Transform(Clip, inverse);
        if (!double.IsFinite(visible.Left) || !double.IsFinite(visible.Top)
            || !double.IsFinite(visible.Right) || !double.IsFinite(visible.Bottom))
            return false;
        var x = (int)Math.Clamp(Math.Floor(visible.Left), 0, width);
        var y = (int)Math.Clamp(Math.Floor(visible.Top), 0, height);
        var right = (int)Math.Clamp(Math.Ceiling(visible.Right), 0, width);
        var bottom = (int)Math.Clamp(Math.Ceiling(visible.Bottom), 0, height);
        if (x >= right || y >= bottom)
            return false;
        bounds = Rectangle.FromLTRB(x, y, right, bottom);
        return true;
    }

    internal bool TryGetDragRegion(int width, int height, int dragEdge, out Rectangle region)
    {
        region = Rectangle.Empty;
        if (dragEdge < 1 || ProjectedLongEdge < Math.Max(width, height)
            || !TryGetSourceBounds(width, height, out var visible))
            return false;
        // Extra pixels let WPF filter the bitmap at the clip edge and allow
        // modest pan between the request and the paint without a second job.
        const int padding = 48;
        visible.Inflate(padding, padding);
        visible.Intersect(new Rectangle(0, 0, width, height));
        var pixels = (long)visible.Width * visible.Height;
        if (pixels > (long)dragEdge * dragEdge || pixels * 2 > (long)width * height)
            return false;
        region = visible;
        return true;
    }

    internal bool CanPaintRegion(int width, int height, Rectangle region)
    {
        if (!TryGetSourceBounds(width, height, out var visible))
            return false;
        visible.Inflate(1, 1);
        visible.Intersect(new Rectangle(0, 0, width, height));
        return region.Contains(visible);
    }

    internal static Rectangle ScaleCrop(RectangleF crop, SizeF canvas, int width, int height)
    {
        var sx = (double)width / canvas.Width;
        var sy = (double)height / canvas.Height;
        var x = Math.Clamp((int)Math.Round(crop.Left * sx), 0, width - 1);
        var y = Math.Clamp((int)Math.Round(crop.Top * sy), 0, height - 1);
        var cropWidth = Math.Clamp((int)Math.Round(crop.Width * sx), 1, width - x);
        var cropHeight = Math.Clamp((int)Math.Round(crop.Height * sy), 1, height - y);
        return new Rectangle(x, y, cropWidth, cropHeight);
    }
}
