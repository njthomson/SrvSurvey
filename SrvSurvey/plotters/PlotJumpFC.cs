using SrvSurvey.game;
using SrvSurvey.widgets;
using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace SrvSurvey.plotters
{
    internal class PlotJumpFC : PlotBase2
    {
        #region def + statics

        public static PlotDef def = new PlotDef()
        {
            name = nameof(PlotJumpFC),
            allowed = allowed,
            ctor = (game, def) => new PlotJumpFC(game, def),
            defaultSize = new Size(180, 200), // Not 100, 80 ?
        };

        public static bool allowed(Game game)
        {
            return Game.settings.autoShowPlotJumpFC
                // NOT suppressed by buildProjectsSuppressOtherOverlays
                && game.cmdr.fcJumpTime?.Count > 0
                && game.isMode(GameMode.CarrierMgmt, GameMode.InternalPanel, GameMode.ExternalPanel, GameMode.CommsPanel, GameMode.RolePanel, GameMode.Flying, GameMode.SuperCruising, GameMode.InTaxi)
                ;
        }

        #endregion

        private System.Windows.Forms.Timer tim;

        private PlotJumpFC(Game game, PlotDef def) : base(game, def)
        {
            this.font = GameColors.Fonts.console_8;
            tim = new()
            {
                Enabled = true,
                Interval = 1000,
            };
            tim.Tick += (s, e) => { this.invalidate(); };
        }

        protected override void onClose()
        {
            tim.Enabled = false;
            tim.Dispose();
        }

        protected override SizeF doRender(Graphics g, TextCursor tt)
        {
            if (!(game.cmdr.fcJumpTime?.Count > 0))
            {
                PlotBase2.remove(def);
                return frame.Size;
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;

            tt.draw(N.eight, "FC Jumping:");
            tt.newLine(N.eight, true);

            var x = 20;
            foreach (var data in game.cmdr.fcJumpTime.ToList())
            {
                if (data.cooldown)
                    drawCooldown(g, tt, x, data);
                else //if (data.time > DateTimeOffset.UtcNow)
                    drawPreJump(g, tt, x, data);
                //else
                //    drawJumping(g, tt, x, data);

                x += 90;
            }

            tt.dtx = x - 25;
            tt.newLine(true);
            return tt.pad(N.oneSix, N.four);
        }

        private void drawCooldown(Graphics g, TextCursor tt, float x, FCJumpData data)
        {
            var remaining = data.end.Subtract(DateTimeOffset.UtcNow.AddSeconds(-2)); // Why is the game counter off by 2 seconds? Who knows...
            if (remaining.TotalSeconds < 0)
            {
                // remove ourselves
                game.cmdr.fcJumpTime!.Remove(data);
                this.invalidate();
                return;
            }
            var totalDurationS = (data.end - data.start).TotalSeconds;
            var r = new Rectangle((int)x, 30, 60, 60);

            var delta = (double)r.Height - ((double)r.Height / totalDurationS * remaining.TotalSeconds);

            var r2 = new RectangleF(x, 30 + (float)delta, 60, 60 - (float)delta);

            // heat symbol: 3 wavy lines over a bar, all proportional to r
            // in dark red
            float w = r.Width, h = r.Height, top = r.Y + h * 0.05f, bot = r.Y + h * 0.8f, d = (bot - top) / 3;
            using (var pen = new Pen(C.redDark, w / 12) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                for (int i = 1; i <= 3; i++)
                {
                    float cx = r.X + w * 0.25f * i;
                    g.DrawBezier(pen, cx, top, cx + w / 8, top + d, cx - w / 8, bot - d, cx, bot);
                }
            g.FillRectangle(C.Brushes.redDark, r.X + w * 0.1f, r.Y + h * 0.9f, w * 0.8f, h * 0.1f);
            // then brighter red, but clipped
            g.Clip = new Region(r2);
            using (var pen = new Pen(C.red, w / 12) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                for (int i = 1; i <= 3; i++)
                {
                    float cx = r.X + w * 0.25f * i;
                    g.DrawBezier(pen, cx, top, cx + w / 8, top + d, cx - w / 8, bot - d, cx, bot);
                }
            g.FillRectangle(C.Brushes.red, r.X + w * 0.1f, r.Y + h * 0.9f, w * 0.8f, h * 0.1f);
            g.ResetClip();

            r.Y = r.Bottom + 4;
            r.Height = (int)N.twenty;

            r.Y += (int)tt.drawCentered(r, data.name).Height + 4;
            r.Y += (int)tt.drawCentered(r, "Cooldown").Height + 4;

            r.Y += (int)tt.drawCentered(r, $"{remaining.Minutes}m {remaining.Seconds}s").Height + 4;

            tt.dty = r.Top;
        }

        private void drawPreJump(Graphics g, TextCursor tt, float x, FCJumpData data)
        {
            var remaining = data.end.Subtract(DateTimeOffset.UtcNow.AddSeconds(-2)); // Why is the game counter off by 2 seconds? Who knows...
            if (remaining.TotalSeconds < 0)
            {
                // switch to cooldown
                data.start = data.end;
                data.end = data.end.AddSeconds(290); // 4m 50s cooldown
                data.cooldown = true;
                game.cmdr.Save();
                this.invalidate();
                return;
            }

            var r = new Rectangle((int)x, 30, 60, 60);
            g.DrawEllipse(C.Pens.orangeDark1, r);

            var totalDurationS = Math.Ceiling((data.end - data.start).TotalSeconds) + 1;
            var noCancelDurationS = 600; // 10m in seconds
            var lockdownDurationS = 200; // 3m 20s in seconds

            // draw a slowly filling circle
            var angleProgress = 360d / totalDurationS * remaining.TotalSeconds;
            var angleLockdown = 360d / totalDurationS * lockdownDurationS;
            var angleNoCancel = 360d / totalDurationS * noCancelDurationS;

            try
            {
                g.FillPie(C.Brushes.redDark, r, -90, -(float)angleLockdown);
                g.FillPie(C.Brushes.cyanDarker, r, -90, 360 - (float)angleProgress);
                g.DrawArc(C.Pens.orange2r, r, -90, -(float)angleNoCancel);
                g.DrawArc(C.Pens.red3r, r, -90, -(float)angleLockdown);

                g.DrawArc(C.Pens.cyanDark3r, r, -90, 360 - (float)angleProgress);
                g.DrawPie(C.Pens.cyanDark1, r, -90, 360 - (float)angleProgress);
            }
            catch (Exception ex)
            {
                Game.log(ex);
                Debugger.Break();
            }

            r.Y = r.Bottom + 4;
            r.Width = 80; r.X -= 10;
            r.Height = (int)N.twenty;

            var txt = remaining.TotalSeconds < lockdownDurationS
                ? "Pads locked" : remaining.TotalSeconds < noCancelDurationS
                ? "Jump locked" : "Scheduled";

            r.Y += (int)tt.drawCentered(r, data.name).Height + 4;
            r.Y += (int)tt.drawCentered(r, txt).Height + 4;
            r.Y += (int)tt.drawCentered(r, $"{remaining.Minutes}m {remaining.Seconds}s").Height + 4;

            tt.dty = r.Top;
        }

        private void drawJumping(Graphics g, TextCursor tt, float x, FCJumpData data)
        {
            var remaining = data.end.Subtract(DateTimeOffset.UtcNow);

            var r = new Rectangle((int)x, 30, 60, 60);
            var r2 = new Rectangle((int)x, 30, 60, 60);
            //g.DrawRectangle(C.Pens.red1, r);

            //var totalDurationS = 15 * 60; // 15 mins in seconds
            //var lockdownDurationS = 200; // 3m 20s in seconds

            // draw a slowly filling circle
            //var angle = 360d / totalDurationS * remaining.TotalSeconds;

            // duration until landing pad lockdown
            //var angle2 = 360d / totalDurationS * lockdownDurationS;

            // gold outer
            g.FillEllipse(C.Brushes.orangeDark, r);
            g.DrawEllipse(C.Pens.menuGold3r, r);
            // black inner, growing over time but constrained
            var delta = -30 - (int)((r2.Width / 2d) / 60 * -remaining.TotalSeconds);
            if (delta > -32) delta = -32;
            if (delta < -54) delta = -54;

            r2.Inflate(delta, delta);
            g.FillEllipse(C.Brushes.black, r2);
            g.DrawEllipse(C.Pens.menuGold3r, r2);

            r.Y = r.Bottom;
            r.Height = (int)N.twenty;

            r.Y += (int)tt.drawCentered(r, data.name).Height + 4;
            r.Y += (int)tt.drawCentered(r, "jumping").Height + 4;

            r.Y += (int)tt.drawCentered(r, $"{-remaining.TotalSeconds:N0}s").Height + 4;

            tt.dty = r.Top;
        }
    }
}
