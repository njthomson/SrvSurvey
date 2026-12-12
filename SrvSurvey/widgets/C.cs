using SrvSurvey.game;
using System.Drawing.Drawing2D;

namespace SrvSurvey.widgets
{
    /// <summary>
    /// Repository of all named colors, pens and brushes
    /// </summary>
    internal static class C
    {
        // seed with default values
        private static readonly Theme theme = Theme.loadTheme();

        /// <summary> Get a named colour </summary>
        public static Color c(string name)
        {
            if (!theme.ContainsKey(name))
            {
                // named color not found, pull from the original theme?
                // (This is unlikely to happen now, unless code is trying to use a new colour not added to the default theme)
                var defaultTheme = Theme.loadTheme(true);
                if (!defaultTheme.ContainsKey(name))
                    throw new Exception($"Unexpected color name: {name}");

                // update theme and save
                theme.update(name, defaultTheme[name]);
            }
            return theme[name];
        }

        private static Color adjustRGB(Color src, float delta)
        {
            var r = Math.Min(255, src.R * delta);
            var g = Math.Min(255, src.G * delta);
            var b = Math.Min(255, src.B * delta);
            return Color.FromArgb(src.A, (int)r, (int)g, (int)b);
        }

        #region common colors

        public static Color orange = c("orange");
        public static Color orangeDim = Color.FromArgb(100, c("orange"));
        public static Color orangeDark = c("orangeDark");
        public static Color orangeDarker = Color.FromArgb(100, c("orangeDark"));

        public static Color cyan = c("cyan");
        public static Color cyanDark = c("cyanDark");
        public static Color cyanDarker = Color.FromArgb(100, c("cyanDark"));

        public static Color red = c("red");
        public static Color redDark = c("redDark");

        public static Color yellow = c("yellow");
        public static Color green = c("green");
        public static Color greenDark = c("greenDark");

        public static Color white = c("white");
        public static Color black = c("black");
        public static Color menuGold = c("menuGold");
        public static Color grey = c("grey");

        // dynamically calculated colors that are brighter or darker than their originals

        public static Color oranger => beOranger.Value;
        private static Lazy<Color> beOranger = new Lazy<Color>(() => adjustRGB(c("orange"), 1.2f));

        public static Color oranged => beOranged.Value;
        private static Lazy<Color> beOranged = new Lazy<Color>(() => adjustRGB(c("orange"), 0.8f));

        #endregion

        public static class Pens
        {
            public static Pen orange1 = orange.toPen(1);
            public static Pen orange2 = orange.toPen(2);
            public static Pen orange4 = orange.toPen(4);

            public static Pen orange2r = orange.toPen(2, LineCap.Round);
            public static Pen orange3r = orange.toPen(3, LineCap.Round);
            public static Pen orange4r = orange.toPen(4, LineCap.Round);

            public static Pen orangeDark1 = orangeDark.toPen(1);
            public static Pen orangeDark2 = orangeDark.toPen(2);
            public static Pen orangeDark3 = orangeDark.toPen(3);
            public static Pen orangeDark4 = orangeDark.toPen(4);

            public static Pen orangeDarker1 = orangeDarker.toPen(1);

            public static Pen orangeDark2r = orangeDark.toPen(2, LineCap.Round);
            public static Pen orangeDark3r = orangeDark.toPen(3, LineCap.Round);

            public static Pen cyan1 = cyan.toPen(1);
            public static Pen cyan2 = cyan.toPen(2);
            public static Pen cyan2r = cyan.toPen(2, LineCap.Round);
            public static Pen cyan3 = cyan.toPen(3);
            public static Pen cyan3r = cyan.toPen(3, LineCap.Round);
            public static Pen cyan4 = cyan.toPen(4);

            public static Pen cyanDark1 = cyanDark.toPen(1);
            public static Pen cyanDark2 = cyanDark.toPen(2);
            public static Pen cyanDark3r = cyanDark.toPen(3, LineCap.Round);

            public static Pen black1 = Color.Black.toPen(1);
            public static Pen black2 = Color.Black.toPen(2);
            public static Pen black3r = Color.Black.toPen(3, LineCap.Round);
            public static Pen black4 = Color.Black.toPen(4);
            public static Pen blackish4 = Color.FromArgb(100, C.black).toPen(4);

            public static Pen red1 = red.toPen(1);
            //public static Pen red2 = red.toPen(2);
            public static Pen red3r = red.toPen(3, LineCap.Round);

            public static Pen redDark1 = redDark.toPen(1);

            public static Pen yellow2 = yellow.toPen(2);

            public static Pen menuGold1 = menuGold.toPen(1);
            public static Pen menuGold2r = menuGold.toPen(2, LineCap.Round);
            public static Pen menuGold3r = menuGold.toPen(3, LineCap.Round);
            public static Pen menuGold4 = menuGold.toPen(4);

            public static Pen green2 = green.toPen(2);

            public static Pen grey1 = grey.toPen(1);
            public static Pen grey3 = grey.toPen(3);
        }

        public static class Brushes
        {
            public static Brush orange = C.orange.toBrush();
            public static Brush orangeDark = C.orangeDark.toBrush();
            //public static Brush orangeDarker = C.orangeDarker.toBrush();
            public static Brush cyan = C.cyan.toBrush();
            public static Brush cyanDark = C.cyanDark.toBrush();
            public static Brush cyanDarker = C.cyanDarker.toBrush();

            public static Brush black = Color.Black.toBrush();
            public static Brush red = C.red.toBrush();
            public static Brush redDark = C.redDark.toBrush();
            //public static Brush yellow = C.yellow.toBrush();
            //public static Brush green = C.green.toBrush();
            public static Brush grey = C.grey.toBrush();

            public static Brush menuGold = C.menuGold.toBrush();

            public static Brush orangeDiag = new HatchBrush(HatchStyle.WideUpwardDiagonal, Color.FromArgb(199, C.orangeDarker));
        }

        internal class Bio
        {
            public static Color gold = c("bio.gold");
            public static Color goldDark = c("bio.goldDark");
            public static Brush brushGold = gold.toBrush();
            public static Pen penGold4 = gold.toPen(4f);
            public static Pen penGoldDark1 = goldDark.toPen(1f);

            public static Brush brushUnknown = c("bio.unknown").toBrush();
            public static Brush brushHatch = new HatchBrush(HatchStyle.DarkUpwardDiagonal, c("bio.hatch"), Color.Transparent);

            public static Color white = c("bio.white");
            public static Color prediction = c("bio.prediction");
        }
        internal class Colonise
        {
            /// <summary> Default: C.green </summary>
            public static Color surplus = c("colonise.surplus");
            /// <summary> Default: C.greenDark </summary>
            public static Color surplusDark = c("colonise.surplusDark");
            /// <summary> Default: C.red </summary>
            public static Color deficit = c("colonise.deficit");
            /// <summary> Default: C.redDark </summary>
            public static Color deficitDark = c("colonise.deficitDark");
            /// <summary> Default: C.yellow </summary>
            public static Color highlight = c("colonise.highlight");
            /// <summary> Default: C.orange </summary>
            public static Color item = c("colonise.item");
            /// <summary> Default: C.orangeDark </summary>
            public static Color itemDark = c("colonise.itemDark");
        }
        internal class FCZ
        {
            public static Color checkpoint = c("fcz.checkpoint");
            public static Color checkpointLocal = c("fcz.checkpointLocal");
            public static Color powerPost = c("fcz.powerPost");

            public static Brush brushCheckpoint = checkpoint.toBrush();
            public static Brush brushCheckpointLocal = checkpointLocal.toBrush();
            public static Pen penCheckpoint = checkpoint.toPen(2);
            public static Pen penCheckpointLocal = checkpointLocal.toPen(2);
            public static Pen penPowerpost = powerPost.toPen(1);
        }
    }

    static class DrawingExtensions
    {
        public static SolidBrush toBrush(this Color color)
        {
            return new SolidBrush(color);
        }

        public static Pen toPen(this Color color, float width)
        {
            return new Pen(color, width * Program.scaleFactor);
        }

        public static Pen toPen(this Color color, float width, LineCap lineCap)
        {
            return new Pen(color, width * Program.scaleFactor)
            {
                StartCap = lineCap,
                EndCap = lineCap,
            };
        }

        public static Pen toPen(this Color color, float width, DashStyle dashStyle)
        {
            return new Pen(color, width * Program.scaleFactor)
            {
                DashStyle = dashStyle,
            };
        }

        /// <summary>
        /// Draw a line relative to the first point.
        /// </summary>
        public static void DrawLineR(this Graphics g, Pen pen, float x, float y, float dx, float dy)
        {
            g.DrawLine(pen, x, y, x + dx, y + dy);
        }


        /// <summary>
        /// Adjust graphics transform, calls the lambda then reverses the adjustments.
        /// </summary>
        public static void Adjust(this Graphics g, float rot, Action func)
        {
            DrawingExtensions.Adjust(g, 0, 0, 0, rot, func);
        }

        /// <summary>
        /// Adjust graphics transform, calls the lambda then reverses the adjustments.
        /// </summary>
        public static void Adjust(this Graphics g, PointF pf, float rot, Action func)
        {
            DrawingExtensions.Adjust(g, 0, pf.X, pf.Y, rot, func);
        }
        /// <summary>
        /// Adjust graphics transform, calls the lambda then reverses the adjustments.
        /// </summary>
        public static void Adjust(this Graphics g, float x, float y, float rot, Action func)
        {
            DrawingExtensions.Adjust(g, 0, x, y, rot, func);
        }

        /// <summary>
        /// Adjust graphics transform, calls the lambda then reverses the adjustments.
        /// </summary>
        public static void Adjust(this Graphics g, float rot1, float x, float y, float rot2, Action func)
        {
            g.RotateTransform(+rot1);
            // Y value only is inverted
            g.TranslateTransform(+x, -y);
            g.RotateTransform(+rot2);

            func();

            g.RotateTransform(-rot2);
            g.TranslateTransform(-x, +y);
            g.RotateTransform(-rot1);
        }

        public static Size drawTextRight(this Graphics g, string text, Font font, Color col, int tx, int ty, int w = 0, int h = 0)
        {
            var flags = TextCursor.defaultTextFlags | TextFormatFlags.WordBreak | TextFormatFlags.NoClipping | TextFormatFlags.GlyphOverhangPadding | TextFormatFlags.NoFullWidthCharacterBreak; // | TextFormatFlags.ExternalLeading
            if (w == 0)
                flags |= TextFormatFlags.SingleLine;

            // measure size
            var sz = TextRenderer.MeasureText(g, text, font, new Size(w, 0), flags);

            // adjust vertical to fit within height constraint
            var dx = h == 0 ? 0 : Util.centerIn(h, sz.Height);

            // draw text within constraints
            var r = new Rectangle(tx - sz.Width, ty + dx, sz.Width, sz.Height);
            TextRenderer.DrawText(g, text, font, r, col, flags);

            //g.DrawRectangle(Pens.Lime, r);
            return sz;
        }


    }

    /// <summary>
    /// Returns alternating colors each time .next() is called. Ideal for row back colors.
    /// </summary>
    public class AlternatingColors
    {
        private int count = 0;

        public Color even;
        public Color odd;

        public AlternatingColors(Color even, Color odd)
        {
            this.even = even;
            this.odd = odd;
        }

        public Color next()
        {
            count++;
            if (count % 2 == 0)
                return this.even;
            else
                return this.odd;
        }

        public static AlternatingColors gridBackColors
        {
            get => Game.settings.darkTheme
                        ? new AlternatingColors(SystemColors.ControlDarkDark, SystemColors.WindowFrame)
                        : new AlternatingColors(SystemColors.Window, SystemColors.Control);
        }
    }
}
