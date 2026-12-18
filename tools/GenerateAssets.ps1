param(
    [string]$PreviewPath = ""
)

$ErrorActionPreference = "Stop"

Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName PresentationFramework
Add-Type -AssemblyName WindowsBase

$csharpSource = @'
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Solovix.AssetGen
{
    public enum IconVariant
    {
        Normal,
        Setup,
        Uninstall,
        TrayNormal,
        TrayGaming,
        TrayStopped
    }

    public static class SolovixAssetRenderer
    {
        private static Color Hex(string hex)
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }

        private static Brush Solid(string hex)
        {
            var b = new SolidColorBrush(Hex(hex));
            b.Freeze();
            return b;
        }

        private static Pen MakePen(Brush brush, double thickness, bool roundCaps, double[] dashes = null)
        {
            var pen = new Pen(brush, thickness);
            if (roundCaps)
            {
                pen.StartLineCap = PenLineCap.Round;
                pen.EndLineCap = PenLineCap.Round;
                pen.DashCap = PenLineCap.Round;
                pen.LineJoin = PenLineJoin.Round;
            }
            if (dashes != null)
            {
                pen.DashStyle = new DashStyle(dashes, 0);
            }
            pen.Freeze();
            return pen;
        }

        private static PathGeometry MakeBezier(Point p0, Point c1, Point c2, Point p1)
        {
            var fig = new PathFigure { StartPoint = p0, IsClosed = false, IsFilled = false };
            fig.Segments.Add(new BezierSegment(c1, c2, p1, true));
            var geom = new PathGeometry();
            geom.Figures.Add(fig);
            geom.Freeze();
            return geom;
        }

        public static DrawingGroup CreateIconDrawing(int pixelSize, IconVariant variant, bool includeTile = true)
        {
            var root = new DrawingGroup();
            bool smallOptical = pixelSize <= 32;
            bool verySmall = pixelSize <= 24;
            bool isStopped = variant == IconVariant.TrayStopped;
            bool isGaming = variant == IconVariant.TrayGaming;

            // Drawn in 256x256, scaled to pixelSize
            var rootTransform = new ScaleTransform(pixelSize / 256.0, pixelSize / 256.0);
            rootTransform.Freeze();
            root.Transform = rootTransform;

            // Tile bounds (small sizes get a bigger glyph)
            double margin = smallOptical ? 8.0 : 16.0;
            double tileSpan = 256.0 - (margin * 2.0);
            double rx = smallOptical ? 54.0 : 52.0;
            var tileRect = new Rect(margin, margin, tileSpan, tileSpan);
            var tileGeom = new RectangleGeometry(tileRect, rx, rx);
            tileGeom.Freeze();

            if (includeTile)
            {
                // Background squircle fill
                var bgBrush = new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0),
                    EndPoint = new Point(1, 1)
                };
                if (isStopped)
                {
                    bgBrush.GradientStops.Add(new GradientStop(Hex("#232730"), 0.0));
                    bgBrush.GradientStops.Add(new GradientStop(Hex("#191C24"), 0.55));
                    bgBrush.GradientStops.Add(new GradientStop(Hex("#111319"), 1.0));
                }
                else
                {
                    bgBrush.GradientStops.Add(new GradientStop(Hex("#1F2636"), 0.0));
                    bgBrush.GradientStops.Add(new GradientStop(Hex("#131823"), 0.55));
                    bgBrush.GradientStops.Add(new GradientStop(Hex("#0B0E16"), 1.0));
                }
                bgBrush.Freeze();

                var tileGroup = new DrawingGroup { ClipGeometry = tileGeom };
                tileGroup.Children.Add(new GeometryDrawing(bgBrush, null, tileGeom));

                // Glows, clipped to the tile
                if (!isStopped)
                {
                    var coolGlow = new RadialGradientBrush
                    {
                        Center = new Point(182.0 / 256.0, 124.0 / 256.0),
                        GradientOrigin = new Point(182.0 / 256.0, 124.0 / 256.0),
                        RadiusX = 0.42,
                        RadiusY = 0.42
                    };
                    coolGlow.GradientStops.Add(new GradientStop(Hex("#244CC2FF"), 0.0));
                    coolGlow.GradientStops.Add(new GradientStop(Hex("#004CC2FF"), 1.0));
                    coolGlow.Freeze();
                    tileGroup.Children.Add(new GeometryDrawing(coolGlow, null, tileGeom));

                    var warmGlow = new RadialGradientBrush
                    {
                        Center = new Point(72.0 / 256.0, 174.0 / 256.0),
                        GradientOrigin = new Point(72.0 / 256.0, 174.0 / 256.0),
                        RadiusX = 0.34,
                        RadiusY = 0.34
                    };
                    warmGlow.GradientStops.Add(new GradientStop(Hex("#14EF4444"), 0.0));
                    warmGlow.GradientStops.Add(new GradientStop(Hex("#00EF4444"), 1.0));
                    warmGlow.Freeze();
                    tileGroup.Children.Add(new GeometryDrawing(warmGlow, null, tileGeom));
                }

                // Rim
                double rimStroke = smallOptical ? 5.0 : 2.5;
                var rimRect = new Rect(
                    margin + rimStroke * 0.5,
                    margin + rimStroke * 0.5,
                    tileSpan - rimStroke,
                    tileSpan - rimStroke);
                var rimGeom = new RectangleGeometry(rimRect, rx - rimStroke * 0.5, rx - rimStroke * 0.5);
                rimGeom.Freeze();

                Brush rimBrush;
                if (isGaming)
                {
                    var gb = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
                    gb.GradientStops.Add(new GradientStop(Hex("#FFF59E0B"), 0.0));
                    gb.GradientStops.Add(new GradientStop(Hex("#D9F59E0B"), 0.5));
                    gb.GradientStops.Add(new GradientStop(Hex("#80F59E0B"), 1.0));
                    gb.Freeze();
                    rimBrush = gb;
                    rimStroke = smallOptical ? 8.0 : 4.5;
                }
                else if (isStopped)
                {
                    rimBrush = Solid("#4464748B");
                }
                else
                {
                    var rb = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
                    rb.GradientStops.Add(new GradientStop(Hex("#3CFFFFFF"), 0.0));
                    rb.GradientStops.Add(new GradientStop(Hex("#0EFFFFFF"), 1.0));
                    rb.Freeze();
                    rimBrush = rb;
                }
                tileGroup.Children.Add(new GeometryDrawing(null, MakePen(rimBrush, rimStroke, false), rimGeom));
                root.Children.Add(tileGroup);
            }

            // Node positions (spaced out at small sizes)
            double nodeAX = smallOptical ? 68.0 : 72.0;
            double nodeAY = smallOptical ? 72.0 : 82.0;
            double nodeBX = smallOptical ? 68.0 : 72.0;
            double nodeBY = smallOptical ? 184.0 : 174.0;
            double nodeCX = smallOptical ? 188.0 : 186.0;
            double nodeCY = 128.0;

            // Colors
            string activeColor = isStopped ? "#94A3B8" : "#FFFFFF";
            string activeHaloColor = isStopped ? "#1E94A3B8" : "#2BFFFFFF";
            string activeLineGlowColor = isStopped ? "#1A94A3B8" : "#38FFFFFF";
            string targetRingColor = isStopped ? "#2294A3B8" : "#38FFFFFF";

            string waitColor = isStopped ? "#64748B" : "#FF4D4F";
            string waitHaloColor = isStopped ? "#1A64748B" : "#24FF4D4F";

            // Paths
            double whiteStroke = smallOptical ? (verySmall ? 18.0 : 15.5) : 12.0;
            double whiteGlowStroke = smallOptical ? 26.0 : 20.0;
            double redStroke = smallOptical ? (verySmall ? 16.0 : 13.5) : 10.5;
            double[] redDashes = smallOptical ? new[] { 0.7, 2.1 } : new[] { 0.8, 1.9 };

            var activePath = MakeBezier(
                new Point(nodeAX + 14.0, nodeAY),
                new Point(128.0, nodeAY),
                new Point(132.0, nodeCY),
                new Point(nodeCX - 18.0, nodeCY));

            var waitingPath = MakeBezier(
                new Point(nodeBX + (smallOptical ? 28.0 : 26.0), nodeBY),
                new Point(132.0, nodeBY),
                new Point(136.0, nodeCY + 8.0),
                new Point(nodeCX - 28.0, nodeCY + 3.0));

            // B -> C, red dashed
            root.Children.Add(new GeometryDrawing(null, MakePen(Solid(waitColor), redStroke, true, redDashes), waitingPath));

            // A -> C, white
            if (!smallOptical)
            {
                root.Children.Add(new GeometryDrawing(null, MakePen(Solid(activeLineGlowColor), whiteGlowStroke, true), activePath));
            }
            root.Children.Add(new GeometryDrawing(null, MakePen(Solid(activeColor), whiteStroke, true), activePath));

            // A
            double rA = smallOptical ? (verySmall ? 23.0 : 20.0) : 17.0;
            if (!smallOptical)
            {
                var gHaloA = new EllipseGeometry(new Point(nodeAX, nodeAY), 25.0, 25.0);
                gHaloA.Freeze();
                root.Children.Add(new GeometryDrawing(Solid(activeHaloColor), null, gHaloA));
            }
            var gNodeA = new EllipseGeometry(new Point(nodeAX, nodeAY), rA, rA);
            gNodeA.Freeze();
            root.Children.Add(new GeometryDrawing(Solid(activeColor), null, gNodeA));

            // B
            double rB = smallOptical ? (verySmall ? 21.0 : 18.0) : 14.5;
            if (!smallOptical)
            {
                var gHaloB = new EllipseGeometry(new Point(nodeBX, nodeBY), 24.0, 24.0);
                gHaloB.Freeze();
                root.Children.Add(new GeometryDrawing(Solid(waitHaloColor), null, gHaloB));
            }
            var gNodeB = new EllipseGeometry(new Point(nodeBX, nodeBY), rB, rB);
            gNodeB.Freeze();
            if (verySmall)
            {
                // Solid dot at <=24px
                root.Children.Add(new GeometryDrawing(Solid(waitColor), null, gNodeB));
            }
            else
            {
                root.Children.Add(new GeometryDrawing(Solid("#141925"), MakePen(Solid(waitColor), smallOptical ? 8.0 : 6.0, false), gNodeB));
                var gNodeBInner = new EllipseGeometry(new Point(nodeBX, nodeBY), smallOptical ? 6.0 : 5.0, smallOptical ? 6.0 : 5.0);
                gNodeBInner.Freeze();
                root.Children.Add(new GeometryDrawing(Solid(waitColor), null, gNodeBInner));
            }

            // C
            double rC = smallOptical ? (verySmall ? 28.0 : 25.0) : 22.0;
            if (!smallOptical)
            {
                var gRingC = new EllipseGeometry(new Point(nodeCX, nodeCY), 31.0, 31.0);
                gRingC.Freeze();
                root.Children.Add(new GeometryDrawing(null, MakePen(Solid(targetRingColor), 2.5, false), gRingC));
            }
            var gNodeC = new EllipseGeometry(new Point(nodeCX, nodeCY), rC, rC);
            gNodeC.Freeze();
            root.Children.Add(new GeometryDrawing(Solid(activeColor), null, gNodeC));

            // Badges: setup, uninstall, gaming, stopped
            if (variant == IconVariant.Setup)
            {
                DrawCornerActionBadge(root, new Point(196, 196), 44, "#0078D4", "#38BDF8", true, smallOptical);
            }
            else if (variant == IconVariant.Uninstall)
            {
                DrawCornerActionBadge(root, new Point(196, 196), 44, "#B91C1C", "#EF4444", false, smallOptical);
            }
            else if (isGaming)
            {
                var dotPos = smallOptical ? new Point(206, 50) : new Point(202, 54);
                double dotR = smallOptical ? 34.0 : 26.0;
                double cutoutR = dotR + (smallOptical ? 10.0 : 8.0);

                var cutGeom = new EllipseGeometry(dotPos, cutoutR, cutoutR);
                cutGeom.Freeze();
                root.Children.Add(new GeometryDrawing(Solid("#0B0E16"), null, cutGeom));

                var dotGeom = new EllipseGeometry(dotPos, dotR, dotR);
                dotGeom.Freeze();
                root.Children.Add(new GeometryDrawing(Solid("#FBBF24"), null, dotGeom));
            }
            else if (isStopped)
            {
                var dotPos = smallOptical ? new Point(206, 50) : new Point(202, 54);
                double dotR = smallOptical ? 32.0 : 24.0;
                double cutoutR = dotR + (smallOptical ? 10.0 : 8.0);

                var cutGeom = new EllipseGeometry(dotPos, cutoutR, cutoutR);
                cutGeom.Freeze();
                root.Children.Add(new GeometryDrawing(Solid("#111319"), null, cutGeom));

                var dotGeom = new EllipseGeometry(dotPos, dotR, dotR);
                dotGeom.Freeze();
                root.Children.Add(new GeometryDrawing(Solid("#EF4444"), null, dotGeom));
            }

            root.Freeze();
            return root;
        }

        private static void DrawCornerActionBadge(
            DrawingGroup root,
            Point center,
            double radius,
            string gradStart,
            string gradEnd,
            bool isDownload,
            bool smallOptical)
        {
            double r = smallOptical ? radius * 1.12 : radius;
            var cutout = new EllipseGeometry(center, r + (smallOptical ? 9.0 : 7.0), r + (smallOptical ? 9.0 : 7.0));
            cutout.Freeze();
            root.Children.Add(new GeometryDrawing(Solid("#0B0E16"), null, cutout));

            var grad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            grad.GradientStops.Add(new GradientStop(Hex(gradEnd), 0.0));
            grad.GradientStops.Add(new GradientStop(Hex(gradStart), 1.0));
            grad.Freeze();

            var circle = new EllipseGeometry(center, r, r);
            circle.Freeze();
            root.Children.Add(new GeometryDrawing(grad, MakePen(Solid("#48FFFFFF"), 2.0, false), circle));

            double glyphStroke = smallOptical ? 10.5 : 8.0;
            var whitePen = MakePen(Solid("#FFFFFF"), glyphStroke, true);

            if (isDownload)
            {
                // Downward arrow shaft + chevron + tray line
                double s = r * 0.48;
                var shaft = new PathGeometry();
                var f1 = new PathFigure { StartPoint = new Point(center.X, center.Y - s * 0.95), IsClosed = false };
                f1.Segments.Add(new LineSegment(new Point(center.X, center.Y + s * 0.45), true));
                shaft.Figures.Add(f1);
                shaft.Freeze();
                root.Children.Add(new GeometryDrawing(null, whitePen, shaft));

                var chev = new PathGeometry();
                var f2 = new PathFigure { StartPoint = new Point(center.X - s * 0.65, center.Y - s * 0.12), IsClosed = false };
                f2.Segments.Add(new LineSegment(new Point(center.X, center.Y + s * 0.55), true));
                f2.Segments.Add(new LineSegment(new Point(center.X + s * 0.65, center.Y - s * 0.12), true));
                chev.Figures.Add(f2);
                chev.Freeze();
                root.Children.Add(new GeometryDrawing(null, whitePen, chev));

                var tray = new PathGeometry();
                var f3 = new PathFigure { StartPoint = new Point(center.X - s * 0.72, center.Y + s * 0.95), IsClosed = false };
                f3.Segments.Add(new LineSegment(new Point(center.X + s * 0.72, center.Y + s * 0.95), true));
                tray.Figures.Add(f3);
                tray.Freeze();
                root.Children.Add(new GeometryDrawing(null, whitePen, tray));
            }
            else
            {
                // X
                double s = r * 0.40;
                var xGeom = new PathGeometry();
                var f1 = new PathFigure { StartPoint = new Point(center.X - s, center.Y - s), IsClosed = false };
                f1.Segments.Add(new LineSegment(new Point(center.X + s, center.Y + s), true));
                var f2 = new PathFigure { StartPoint = new Point(center.X + s, center.Y - s), IsClosed = false };
                f2.Segments.Add(new LineSegment(new Point(center.X - s, center.Y + s), true));
                xGeom.Figures.Add(f1);
                xGeom.Figures.Add(f2);
                xGeom.Freeze();
                root.Children.Add(new GeometryDrawing(null, whitePen, xGeom));
            }
        }

        public static RenderTargetBitmap RenderDrawingToBitmap(Drawing drawing, int width, int height)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawDrawing(drawing);
            }
            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        public static void SavePng(BitmapSource bmp, string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(path))
            {
                encoder.Save(fs);
            }
        }

        public static void SaveIconPng(int size, IconVariant variant, string path)
        {
            var drawing = CreateIconDrawing(size, variant, true);
            var bmp = RenderDrawingToBitmap(drawing, size, size);
            SavePng(bmp, path);
        }

        public static void SaveMultiResIco(int[] sizes, IconVariant variant, string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var frames = new List<byte[]>();

            foreach (int size in sizes)
            {
                var drawing = CreateIconDrawing(size, variant, true);
                var rtb = RenderDrawingToBitmap(drawing, size, size);

                if (size >= 64)
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(rtb));
                    using (var ms = new MemoryStream())
                    {
                        encoder.Save(ms);
                        frames.Add(ms.ToArray());
                    }
                }
                else
                {
                    // Convert Pbgra32 to straight Bgra32 for standard 32-bpp ICO DIB
                    var straight = new FormatConvertedBitmap(rtb, PixelFormats.Bgra32, null, 0);
                    int stride = size * 4;
                    var pixels = new byte[stride * size];
                    straight.CopyPixels(pixels, stride, 0);

                    int andStride = ((size + 31) / 32) * 4;
                    int andSize = andStride * size;

                    using (var ms = new MemoryStream())
                    using (var bw = new BinaryWriter(ms))
                    {
                        // BITMAPINFOHEADER (40 bytes)
                        bw.Write((uint)40);              // biSize
                        bw.Write((int)size);             // biWidth
                        bw.Write((int)(size * 2));       // biHeight (XOR + AND)
                        bw.Write((ushort)1);             // biPlanes
                        bw.Write((ushort)32);            // biBitCount
                        bw.Write((uint)0);               // biCompression (BI_RGB)
                        bw.Write((uint)(pixels.Length + andSize)); // biSizeImage
                        bw.Write((int)0);                // biXPelsPerMeter
                        bw.Write((int)0);                // biYPelsPerMeter
                        bw.Write((uint)0);               // biClrUsed
                        bw.Write((uint)0);               // biClrImportant

                        // Bottom-up BGRA XOR pixels
                        for (int y = size - 1; y >= 0; y--)
                        {
                            bw.Write(pixels, y * stride, stride);
                        }

                        // Bottom-up 1-bit AND mask (0 = use alpha channel; 1 = transparent when alpha==0)
                        for (int y = size - 1; y >= 0; y--)
                        {
                            var rowMask = new byte[andStride];
                            for (int x = 0; x < size; x++)
                            {
                                byte alpha = pixels[y * stride + x * 4 + 3];
                                if (alpha == 0)
                                {
                                    rowMask[x >> 3] |= (byte)(0x80 >> (x & 7));
                                }
                            }
                            bw.Write(rowMask);
                        }

                        bw.Flush();
                        frames.Add(ms.ToArray());
                    }
                }
            }

            using (var fs = File.Create(path))
            using (var bw = new BinaryWriter(fs))
            {
                // ICONDIR
                bw.Write((ushort)0);              // idReserved
                bw.Write((ushort)1);              // idType (1 = ICO)
                bw.Write((ushort)sizes.Length);   // idCount

                int offset = 6 + (16 * sizes.Length);
                for (int i = 0; i < sizes.Length; i++)
                {
                    int s = sizes[i];
                    byte dim = (byte)(s >= 256 ? 0 : s);
                    bw.Write(dim);                // bWidth
                    bw.Write(dim);                // bHeight
                    bw.Write((byte)0);            // bColorCount
                    bw.Write((byte)0);            // bReserved
                    bw.Write((ushort)1);          // wPlanes
                    bw.Write((ushort)32);         // wBitCount
                    bw.Write((uint)frames[i].Length); // dwBytesInRes
                    bw.Write((uint)offset);       // dwImageOffset
                    offset += frames[i].Length;
                }

                foreach (var data in frames)
                {
                    bw.Write(data);
                }
            }
        }

        public static void SaveBannerPng(string path)
        {
            const int w = 1280;
            const int h = 640;

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                // Background
                var bg = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
                bg.GradientStops.Add(new GradientStop(Hex("#0F131C"), 0.0));
                bg.GradientStops.Add(new GradientStop(Hex("#141925"), 0.55));
                bg.GradientStops.Add(new GradientStop(Hex("#0B0E16"), 1.0));
                bg.Freeze();
                dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));

                // Glow behind the icon
                var glow1 = new RadialGradientBrush
                {
                    Center = new Point(0.24, 0.50),
                    GradientOrigin = new Point(0.24, 0.50),
                    RadiusX = 0.35,
                    RadiusY = 0.55
                };
                glow1.GradientStops.Add(new GradientStop(Hex("#244CC2FF"), 0.0));
                glow1.GradientStops.Add(new GradientStop(Hex("#004CC2FF"), 1.0));
                glow1.Freeze();
                dc.DrawRectangle(glow1, null, new Rect(0, 0, w, h));

                var glow2 = new RadialGradientBrush
                {
                    Center = new Point(0.20, 0.65),
                    GradientOrigin = new Point(0.20, 0.65),
                    RadiusX = 0.25,
                    RadiusY = 0.42
                };
                glow2.GradientStops.Add(new GradientStop(Hex("#14EF4444"), 0.0));
                glow2.GradientStops.Add(new GradientStop(Hex("#00EF4444"), 1.0));
                glow2.Freeze();
                dc.DrawRectangle(glow2, null, new Rect(0, 0, w, h));

                // Grid
                var gridPen = MakePen(Solid("#0CFFFFFF"), 1.0, false);
                for (int x = 64; x < w; x += 64) dc.DrawLine(gridPen, new Point(x, 0), new Point(x, h));
                for (int y = 64; y < h; y += 64) dc.DrawLine(gridPen, new Point(0, y), new Point(w, y));

                // Lines on the right
                var decoWhite = MakePen(Solid("#14FFFFFF"), 3.0, true);
                var decoRed = MakePen(Solid("#22FF4D4F"), 3.0, true, new[] { 1.4, 2.4 });
                dc.DrawGeometry(null, decoWhite, MakeBezier(new Point(920, 120), new Point(1080, 120), new Point(1110, 290), new Point(1240, 290)));
                dc.DrawGeometry(null, decoRed, MakeBezier(new Point(920, 480), new Point(1080, 480), new Point(1110, 310), new Point(1220, 300)));

                // Icon on the left
                var iconGroup = CreateIconDrawing(280, IconVariant.Normal, true);
                dc.PushTransform(new TranslateTransform(110, 180));
                dc.DrawDrawing(iconGroup);
                dc.Pop();

                // Typography
                var tfSemi = new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                var tfReg = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                var tfMono = new Typeface(new FontFamily("Cascadia Code, Consolas"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

                var titleFt = new FormattedText("Solovix", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tfSemi, 88, Solid("#F8FAFC"), 1.0);
                dc.DrawText(titleFt, new Point(440, 188));

                var subFt = new FormattedText("Local LLM Router & VRAM Coordinator for Windows 11", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tfReg, 27, Solid("#CBD5E1"), 1.0);
                dc.DrawText(subFt, new Point(444, 302));

                // Feature pills
                string[] pills = { "Ollama · Strata · LM Studio · llama.cpp · vLLM", "Smart Queue & RAM Park", "Gaming Mode" };
                double px = 444;
                double py = 374;
                foreach (var label in pills)
                {
                    var pFt = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tfMono, 15.5, Solid("#E2E8F0"), 1.0);
                    double pw = pFt.Width + 28;
                    var pillRect = new Rect(px, py, pw, 36);
                    dc.DrawRoundedRectangle(Solid("#14FFFFFF"), MakePen(Solid("#28FFFFFF"), 1.0, false), pillRect, 18, 18);
                    dc.DrawText(pFt, new Point(px + 14, py + 8));
                    px += pw + 12;
                }

                // Endpoint badge
                var epFt = new FormattedText("http://127.0.0.1:11111/v1", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tfMono, 17, Solid("#4CC2FF"), 1.0);
                dc.DrawText(epFt, new Point(444, 444));
            }

            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            SavePng(rtb, path);
        }

        public static void SavePreviewSheet(string path)
        {
            const int w = 1320;
            const int h = 880;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                // Left half dark, right half light
                dc.DrawRectangle(Solid("#18191D"), null, new Rect(0, 0, w / 2.0, h));
                dc.DrawRectangle(Solid("#F3F5F9"), null, new Rect(w / 2.0, 0, w / 2.0, h));

                var tf = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
                dc.DrawText(new FormattedText("DARK BACKGROUND (#18191D)", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 15, Solid("#A6AEBB"), 1.0), new Point(24, 18));
                dc.DrawText(new FormattedText("LIGHT BACKGROUND (#F3F5F9)", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 15, Solid("#5B6472"), 1.0), new Point(w / 2.0 + 24, 18));

                var variants = new[]
                {
                    Tuple.Create("App", IconVariant.Normal),
                    Tuple.Create("Setup", IconVariant.Setup),
                    Tuple.Create("Uninstall", IconVariant.Uninstall),
                    Tuple.Create("Tray Active", IconVariant.TrayNormal),
                    Tuple.Create("Tray Gaming", IconVariant.TrayGaming),
                    Tuple.Create("Tray Stopped", IconVariant.TrayStopped)
                };
                int[] sizes = { 128, 64, 32, 24, 16 };

                for (int row = 0; row < variants.Length; row++)
                {
                    double y = 58 + row * 134;
                    var v = variants[row];

                    // Dark side
                    dc.DrawText(new FormattedText(v.Item1, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 14, Solid("#F5F7FA"), 1.0), new Point(24, y + 48));
                    double x = 130;
                    foreach (int s in sizes)
                    {
                        var dr = CreateIconDrawing(s, v.Item2, true);
                        dc.PushTransform(new TranslateTransform(x, y + (128 - s) / 2.0));
                        dc.DrawDrawing(dr);
                        dc.Pop();
                        dc.DrawText(new FormattedText(s + "px", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 11, Solid("#94A3B8"), 1.0), new Point(x, y + 114));
                        x += Math.Max(s, 42) + 22;
                    }

                    // Light side
                    double lx = w / 2.0 + 24;
                    dc.DrawText(new FormattedText(v.Item1, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 14, Solid("#14171C"), 1.0), new Point(lx, y + 48));
                    lx += 106;
                    foreach (int s in sizes)
                    {
                        var dr = CreateIconDrawing(s, v.Item2, true);
                        dc.PushTransform(new TranslateTransform(lx, y + (128 - s) / 2.0));
                        dc.DrawDrawing(dr);
                        dc.Pop();
                        dc.DrawText(new FormattedText(s + "px", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 11, Solid("#5B6472"), 1.0), new Point(lx, y + 114));
                        lx += Math.Max(s, 42) + 22;
                    }
                }
            }

            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            SavePng(rtb, path);
        }
    }
}
'@

Add-Type -TypeDefinition $csharpSource -ReferencedAssemblies @(
    "PresentationCore",
    "PresentationFramework",
    "WindowsBase",
    "System.Xaml"
)

$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$iconsDir = Join-Path $root "assets\icons"
$pngDir = Join-Path $root "assets\png"
New-Item -ItemType Directory -Force -Path $iconsDir | Out-Null
New-Item -ItemType Directory -Force -Path $pngDir | Out-Null

$appSizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$traySizes = @(16, 20, 24, 32, 40, 48, 64)
$pngSizes = @(16, 24, 32, 48, 64, 128, 256, 512, 1024)

Write-Host "Generating .ico files..."
[Solovix.AssetGen.SolovixAssetRenderer]::SaveMultiResIco($appSizes, [Solovix.AssetGen.IconVariant]::Normal, (Join-Path $iconsDir "solovix.ico"))
[Solovix.AssetGen.SolovixAssetRenderer]::SaveMultiResIco($appSizes, [Solovix.AssetGen.IconVariant]::Setup, (Join-Path $iconsDir "solovix-setup.ico"))
[Solovix.AssetGen.SolovixAssetRenderer]::SaveMultiResIco($appSizes, [Solovix.AssetGen.IconVariant]::Uninstall, (Join-Path $iconsDir "solovix-uninstall.ico"))
[Solovix.AssetGen.SolovixAssetRenderer]::SaveMultiResIco($traySizes, [Solovix.AssetGen.IconVariant]::TrayNormal, (Join-Path $iconsDir "solovix-tray-normal.ico"))
[Solovix.AssetGen.SolovixAssetRenderer]::SaveMultiResIco($traySizes, [Solovix.AssetGen.IconVariant]::TrayGaming, (Join-Path $iconsDir "solovix-tray-gaming.ico"))
[Solovix.AssetGen.SolovixAssetRenderer]::SaveMultiResIco($traySizes, [Solovix.AssetGen.IconVariant]::TrayStopped, (Join-Path $iconsDir "solovix-tray-stopped.ico"))

Write-Host "Generating .png files..."
foreach ($s in $pngSizes) {
    [Solovix.AssetGen.SolovixAssetRenderer]::SaveIconPng($s, [Solovix.AssetGen.IconVariant]::Normal, (Join-Path $pngDir "solovix-$s.png"))
}
[Solovix.AssetGen.SolovixAssetRenderer]::SaveIconPng(256, [Solovix.AssetGen.IconVariant]::Setup, (Join-Path $pngDir "solovix-setup-256.png"))
[Solovix.AssetGen.SolovixAssetRenderer]::SaveIconPng(256, [Solovix.AssetGen.IconVariant]::Uninstall, (Join-Path $pngDir "solovix-uninstall-256.png"))
[Solovix.AssetGen.SolovixAssetRenderer]::SaveIconPng(64, [Solovix.AssetGen.IconVariant]::TrayNormal, (Join-Path $pngDir "solovix-tray-normal-64.png"))
[Solovix.AssetGen.SolovixAssetRenderer]::SaveIconPng(64, [Solovix.AssetGen.IconVariant]::TrayGaming, (Join-Path $pngDir "solovix-tray-gaming-64.png"))
[Solovix.AssetGen.SolovixAssetRenderer]::SaveIconPng(64, [Solovix.AssetGen.IconVariant]::TrayStopped, (Join-Path $pngDir "solovix-tray-stopped-64.png"))
[Solovix.AssetGen.SolovixAssetRenderer]::SaveBannerPng((Join-Path $pngDir "solovix-banner.png"))

if (-not [string]::IsNullOrWhiteSpace($PreviewPath)) {
    Write-Host "Generating preview sheet at $PreviewPath..."
    [Solovix.AssetGen.SolovixAssetRenderer]::SavePreviewSheet($PreviewPath)
}

Write-Host "All assets generated successfully."
