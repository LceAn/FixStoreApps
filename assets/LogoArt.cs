using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text;

namespace StoreAppGuard
{
    //  ============================================================
    //  StoreAppGuard logo artwork.
    //  A shopping bag whose body tapers to a point like a shield (handle above the rim), carrying a
    //  check mark: "store apps" + "guard" + "verified it really launches".
    //  Every shape is defined once, in a 256 x 256 design space. The same numbers feed the GDI+
    //  renderer (PNG / ICO) and the SVG export, so the two cannot drift apart.
    //  Regenerate everything with  assets\make-logo.ps1  (no SDK, no extra tools needed).
    //  ============================================================
    public static class LogoArt
    {
        public const float Line = 1f, Curve = 3f;       // segment kind, first number of each row

        /// <summary>Bag body / shield. Clockwise, starting on the top rim. A row is { Line, x, y } or { Curve, c1x, c1y, c2x, c2y, x, y }.</summary>
        public static readonly float[] BodyStart = { 74f, 78f };
        public static readonly float[][] Body =
        {
            new float[] { Line, 182, 78 },                                 // rim
            new float[] { Curve, 192, 78, 198, 84, 198, 94 },          // top-right corner
            new float[] { Curve, 198, 110, 200, 122, 203, 134 },       // right side
            new float[] { Curve, 196, 178, 166, 201, 128, 214 },       // down to the point
            new float[] { Curve, 90, 201, 60, 178, 53, 134 },
            new float[] { Curve, 56, 122, 58, 110, 58, 94 },           // left side
            new float[] { Curve, 58, 84, 64, 78, 74, 78 },             // top-left corner
        };

        /// <summary>Bag handle, standing on the rim.</summary>
        public static readonly float[] HandleStart = { 98f, 84f };
        public static readonly float[][] Handle =
        {
            new float[] { Line, 98, 66 },
            new float[] { Curve, 98, 46, 110, 40, 128, 40 },
            new float[] { Curve, 146, 40, 158, 46, 158, 66 },
            new float[] { Line, 158, 84 },
        };
        public const float HandleWidth = 15f;

        /// <summary>Check mark: left end, corner, right end.</summary>
        public static readonly float[] CheckStart = { 92f, 141f };
        public static readonly float[] CheckCorner = { 119f, 169f };
        public static readonly float[] CheckEnd = { 165f, 116f };
        public const float CheckWidth = 16f;

        private const float CX = 128f, CY = 128f;      // everything is scaled around the centre
        private const float Art = 1.04f;               // overall size inside the plate

        // ---------------- palette ----------------

        public sealed class Palette
        {
            public Color PlateA, PlateB;     // plate gradient, top-left to bottom-right
            public Color InkA, InkB;         // check mark gradient, top to bottom
            public Color BodyLow;            // bottom of the bag body
            public Color Fold;               // tint of the right half of the body
        }

        public static Palette DefaultPalette()
        {
            Palette p = new Palette();
            p.PlateA = Color.FromArgb(255, 0x1B, 0x60, 0xDC);
            p.PlateB = Color.FromArgb(255, 0x21, 0xA3, 0xF0);
            p.InkA = Color.FromArgb(255, 0x10, 0x4F, 0xC6);
            p.InkB = Color.FromArgb(255, 0x0A, 0x7E, 0xCA);
            p.BodyLow = Color.FromArgb(255, 0xE2, 0xED, 0xFB);
            p.Fold = Color.FromArgb(18, 0x1E, 0x5A, 0xB0);
            return p;
        }

        // ---------------- paths ----------------

        private static PointF Pt(float x, float y) { return new PointF(x, y); }

        private static GraphicsPath Path(float[] start, float[][] rows, bool close, float k)
        {
            GraphicsPath p = new GraphicsPath(FillMode.Winding);
            PointF prev = Pt(start[0], start[1]);
            p.StartFigure();
            foreach (float[] r in rows)
            {
                PointF end = r[0] == Curve ? Pt(r[5], r[6]) : Pt(r[1], r[2]);
                if (r[0] == Curve) p.AddBezier(prev, Pt(r[1], r[2]), Pt(r[3], r[4]), end);
                else p.AddLine(prev, end);
                prev = end;
            }
            if (close) p.CloseFigure();
            p.Transform(new Matrix(Art * k, 0f, 0f, Art * k, CX * (1f - Art * k), CY * (1f - Art * k)));
            return p;
        }

        private static GraphicsPath CheckPath(float k)
        {
            GraphicsPath p = new GraphicsPath(FillMode.Winding);
            p.AddLine(Pt(CheckStart[0], CheckStart[1]), Pt(CheckCorner[0], CheckCorner[1]));
            p.AddLine(Pt(CheckCorner[0], CheckCorner[1]), Pt(CheckEnd[0], CheckEnd[1]));
            p.Transform(new Matrix(Art * k, 0f, 0f, Art * k, CX * (1f - Art * k), CY * (1f - Art * k)));
            return p;
        }

        private static Bitmap highlight;

        /// <summary>
        /// A white radial falloff (centre (60, 50), radius 190 in design space, drawn into the rect (-130,-140,380,380)).
        /// Computed pixel by pixel on a small tile and let loose with bicubic scaling: GDI+'s own path gradient
        /// brush breaks down on shapes this large and partly off-canvas.
        /// </summary>
        private static Bitmap Highlight()
        {
            if (highlight != null) return highlight;
            const int n = 96;
            Bitmap b = new Bitmap(n, n, PixelFormat.Format32bppArgb);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    double dx = (x + 0.5) * 2.0 / n - 1.0, dy = (y + 0.5) * 2.0 / n - 1.0;
                    double d = Math.Min(1.0, Math.Sqrt(dx * dx + dy * dy));
                    double f = 1.0 - d;
                    b.SetPixel(x, y, Color.FromArgb((int)Math.Round(51 * f * f), 255, 255, 255));
                }
            highlight = b;
            return b;
        }

        private static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
        {
            GraphicsPath p = new GraphicsPath();
            float d = r * 2f;
            p.AddArc(x, y, d, d, 180f, 90f);
            p.AddArc(x + w - d, y, d, d, 270f, 90f);
            p.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
            p.AddArc(x, y + h - d, d, d, 90f, 90f);
            p.CloseFigure();
            return p;
        }

        // ---------------- rendering ----------------

        /// <summary>Draw the logo into a square of <paramref name="size"/> device pixels.</summary>
        /// <param name="k">scale of the bag around the centre. Small icons use a bigger bag and no handle.</param>
        public static void Draw(Graphics g, float size, Palette pal, float k, bool handle, bool fold)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            float s = size / 256f;
            g.ScaleTransform(s, s);

            // plate
            using (GraphicsPath plate = RoundRect(0f, 0f, 256f, 256f, 60f))
            {
                using (LinearGradientBrush b = new LinearGradientBrush(new RectangleF(0f, 0f, 256f, 256f), pal.PlateA, pal.PlateB, 45f))
                    g.FillPath(b, plate);
                GraphicsState st = g.Save();
                g.SetClip(plate);          // soft light from the top-left corner
                g.DrawImage(Highlight(), -130f, -140f, 380f, 380f);     // cached tile, never disposed
                g.Restore(st);
            }

            // bag body
            using (GraphicsPath body = Path(BodyStart, Body, true, k))
            {
                RectangleF r = body.GetBounds();
                // brushes are built from real rectangles: a brush made from two points with the same x (or y)
                // has a zero-width area and GDI+ shades it unpredictably
                using (LinearGradientBrush b = new LinearGradientBrush(new RectangleF(r.X - 1f, r.Top, r.Width + 2f, r.Height), Color.White, pal.BodyLow, LinearGradientMode.Vertical))
                    g.FillPath(b, body);
                if (fold)
                {
                    // the right side falls gently into shade (no seam down the middle).
                    // A gradient brush tiles by default and refuses WrapMode.Clamp, so the brush covers the whole
                    // fill rectangle and stays fully transparent until the middle.
                    GraphicsState st = g.Save();
                    g.SetClip(body);
                    RectangleF fr = new RectangleF(r.X, r.Top - 2f, r.Width, r.Height + 4f);
                    Color clear = Color.FromArgb(0, pal.Fold);
                    using (LinearGradientBrush t = new LinearGradientBrush(fr, clear, pal.Fold, LinearGradientMode.Horizontal))
                    {
                        t.InterpolationColors = new ColorBlend
                        {
                            Colors = new Color[] { clear, clear, pal.Fold },
                            Positions = new float[] { 0f, (CX - r.X) / r.Width, 1f }
                        };
                        g.FillRectangle(t, fr);
                    }
                    g.Restore(st);
                }
            }

            // handle
            if (handle)
            {
                using (GraphicsPath hp = Path(HandleStart, Handle, false, k))
                using (Pen pen = new Pen(Color.White, HandleWidth * k))     // world units: the graphics is scaled to the design space
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                    g.DrawPath(pen, hp);
                }
            }

            // check mark
            using (LinearGradientBrush ink = new LinearGradientBrush(new RectangleF(80f, 110f, 96f, 62f), pal.InkA, pal.InkB, LinearGradientMode.Vertical))
            using (GraphicsPath cp = CheckPath(k))
            using (Pen pen2 = new Pen(ink, CheckWidth * k))
            {
                pen2.StartCap = LineCap.Round; pen2.EndCap = LineCap.Round; pen2.LineJoin = LineJoin.Round;
                g.DrawPath(pen2, cp);
            }
        }

        /// <summary>Render at 4x and downscale, which gives clean anti-aliased edges at every size.</summary>
        public static Bitmap Render(int size, float k, bool handle, bool fold)
        {
            return Render(size, DefaultPalette(), k, handle, fold);
        }

        public static Bitmap Render(int size, Palette pal, float k, bool handle, bool fold)
        {
            const int ss = 4;
            Bitmap big = new Bitmap(size * ss, size * ss, PixelFormat.Format32bppArgb);
            try
            {
                using (Graphics g = Graphics.FromImage(big))
                {
                    g.Clear(Color.Transparent);
                    Draw(g, size * ss, pal, k, handle, fold);
                }
                Bitmap small = new Bitmap(size, size, PixelFormat.Format32bppArgb);
                using (Graphics g2 = Graphics.FromImage(small))
                {
                    g2.Clear(Color.Transparent);
                    g2.CompositingQuality = CompositingQuality.HighQuality;
                    g2.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g2.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    using (ImageAttributes ia = new ImageAttributes())
                    {
                        ia.SetWrapMode(WrapMode.TileFlipXY);      // no dark fringe along the transparent edge
                        g2.DrawImage(big, new Rectangle(0, 0, size, size), 0, 0, big.Width, big.Height, GraphicsUnit.Pixel, ia);
                    }
                }
                return small;
            }
            finally { big.Dispose(); }
        }

        public static byte[] Png(Bitmap b)
        {
            using (MemoryStream ms = new MemoryStream()) { b.Save(ms, ImageFormat.Png); return ms.ToArray(); }
        }

        /// <summary>Multi-size .ico (PNG-compressed entries, understood by every Windows since Vista).</summary>
        public static void WriteIco(string path, Bitmap[] images)
        {
            byte[][] pngs = new byte[images.Length][];
            for (int i = 0; i < images.Length; i++) pngs[i] = Png(images[i]);
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)images.Length);
                int offset = 6 + 16 * images.Length;          // ICONDIR + one 16-byte ICONDIRENTRY per image
                for (int i = 0; i < images.Length; i++)
                {
                    w.Write((byte)(images[i].Width >= 256 ? 0 : images[i].Width));   // 0 means 256
                    w.Write((byte)(images[i].Height >= 256 ? 0 : images[i].Height));
                    w.Write((byte)0); w.Write((byte)0);                             // colours, reserved
                    w.Write((ushort)1); w.Write((ushort)32);                        // planes, bit depth
                    w.Write(pngs[i].Length);
                    w.Write(offset);                                                  // DWORD: must stay a 4-byte int
                    offset += pngs[i].Length;
                }
                foreach (byte[] p in pngs) w.Write(p);
                w.Flush();
                File.WriteAllBytes(path, ms.ToArray());
            }
        }

        // ---------------- SVG ----------------

        private static string N(float v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }
        private static string Hex(Color c) { return "#" + c.R.ToString("x2") + c.G.ToString("x2") + c.B.ToString("x2"); }

        private static string D(float[] start, float[][] rows)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("M").Append(N(start[0])).Append(' ').Append(N(start[1]));
            foreach (float[] r in rows)
            {
                if (r[0] == Curve)
                    sb.Append("C").Append(N(r[1])).Append(' ').Append(N(r[2])).Append(' ').Append(N(r[3])).Append(' ').Append(N(r[4])).Append(' ')
                      .Append(N(r[5])).Append(' ').Append(N(r[6]));
                else
                    sb.Append("L").Append(N(r[1])).Append(' ').Append(N(r[2]));
            }
            return sb.ToString();
        }

        /// <summary>The full logo as SVG, the design-space twin of <see cref="Draw"/>.</summary>
        public static string Svg(Palette pal)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"256\" height=\"256\" viewBox=\"0 0 256 256\">\n");
            sb.Append("  <defs>\n");
            sb.Append("    <linearGradient id=\"plate\" x1=\"0\" y1=\"0\" x2=\"1\" y2=\"1\"><stop offset=\"0\" stop-color=\"").Append(Hex(pal.PlateA)).Append("\"/><stop offset=\"1\" stop-color=\"").Append(Hex(pal.PlateB)).Append("\"/></linearGradient>\n");
            sb.Append("    <linearGradient id=\"ink\" gradientUnits=\"userSpaceOnUse\" x1=\"0\" y1=\"110.72\" x2=\"0\" y2=\"170.31\"><stop offset=\"0\" stop-color=\"").Append(Hex(pal.InkA)).Append("\"/><stop offset=\"1\" stop-color=\"").Append(Hex(pal.InkB)).Append("\"/></linearGradient>\n");
            sb.Append("    <linearGradient id=\"face\" gradientUnits=\"userSpaceOnUse\" x1=\"0\" y1=\"78\" x2=\"0\" y2=\"214\"><stop offset=\"0\" stop-color=\"#ffffff\"/><stop offset=\"1\" stop-color=\"").Append(Hex(pal.BodyLow)).Append("\"/></linearGradient>\n");
            sb.Append("    <radialGradient id=\"light\" gradientUnits=\"userSpaceOnUse\" cx=\"60\" cy=\"50\" r=\"190\"><stop offset=\"0\" stop-color=\"#ffffff\" stop-opacity=\".2\"/><stop offset=\".5\" stop-color=\"#ffffff\" stop-opacity=\".05\"/><stop offset=\"1\" stop-color=\"#ffffff\" stop-opacity=\"0\"/></radialGradient>\n");
            sb.Append("    <linearGradient id=\"shade\" gradientUnits=\"userSpaceOnUse\" x1=\"128\" y1=\"0\" x2=\"214.5\" y2=\"0\"><stop offset=\"0\" stop-color=\"#1e5ab0\" stop-opacity=\"0\"/><stop offset=\"1\" stop-color=\"#1e5ab0\" stop-opacity=\"").Append(N(pal.Fold.A / 255f)).Append("\"/></linearGradient>\n");
            sb.Append("  </defs>\n");
            sb.Append("  <rect width=\"256\" height=\"256\" rx=\"60\" fill=\"url(#plate)\"/>\n");
            sb.Append("  <rect width=\"256\" height=\"256\" rx=\"60\" fill=\"url(#light)\"/>\n");
            sb.Append("  <g transform=\"translate(").Append(N(CX * (1f - Art))).Append(' ').Append(N(CY * (1f - Art))).Append(") scale(").Append(N(Art)).Append(")\">\n");
            sb.Append("    <path d=\"").Append(D(HandleStart, Handle)).Append("\" fill=\"none\" stroke=\"#ffffff\" stroke-width=\"").Append(N(HandleWidth)).Append("\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/>\n");
            sb.Append("    <path d=\"").Append(D(BodyStart, Body)).Append("Z\" fill=\"url(#face)\"/>\n");
            sb.Append("    <path d=\"").Append(D(BodyStart, Body)).Append("Z\" fill=\"url(#shade)\"/>\n");
            sb.Append("    <path d=\"M").Append(N(CheckStart[0])).Append(' ').Append(N(CheckStart[1])).Append("L").Append(N(CheckCorner[0])).Append(' ').Append(N(CheckCorner[1]))
              .Append("L").Append(N(CheckEnd[0])).Append(' ').Append(N(CheckEnd[1])).Append("\" fill=\"none\" stroke=\"url(#ink)\" stroke-width=\"").Append(N(CheckWidth))
              .Append("\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/>\n");
            sb.Append("  </g>\n");
            sb.Append("</svg>\n");
            return sb.ToString();
        }
    }
}
