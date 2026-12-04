using SrvSurvey.Properties;
using SrvSurvey.widgets;

namespace SrvSurvey.forms
{
    [Draggable]
    internal sealed class FormEddnIntegration : FixedForm
    {
        private readonly bool persistedEnabled;
        private readonly int pendingCount;
        private readonly CheckBox2 checkEnable;

        internal FormEddnIntegration(
            bool stagedEnabled,
            bool persistedEnabled,
            int pendingCount)
        {
            this.persistedEnabled = persistedEnabled;
            this.pendingCount = pendingCount;

            Text = "Configure EDDN Sharing";
            Icon = Icons.set_square;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(660, 380);

            var heading = new Label
            {
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                Location = new Point(20, 18),
                Text = "Elite Dangerous Data Network (EDDN)",
            };

            var disclosure = new Label
            {
                Location = new Point(20, 46),
                Size = new Size(620, 210),
                Text =
                    "SrvSurvey can share public galaxy, station, market, and exploration data with the "
                    + "Elite Dangerous Data Network (EDDN). No account or API key is required, and sharing "
                    + "stays off until you enable it.\r\n\r\n"
                    + "Only newly observed public game events and station files are sent—personal Commander "
                    + "details and past journal history are excluded. Unsent messages wait in a local queue "
                    + "if EDDN is unreachable and are deleted after upload or when you disable sharing.\r\n\r\n"
                    + "This setting applies to all Commander sessions and pauses automatically while multiple "
                    + "Elite clients are running. Enable EDDN uploads in only one app at a time (for example, "
                    + "SrvSurvey or EDMC) to avoid duplicate submissions.",
            };

            checkEnable = new CheckBox2
            {
                AutoSize = true,
                CheckColor = SystemColors.ControlText,
                LineColor = SystemColors.ActiveBorder,
                Location = new Point(20, 268),
                Text = "I choose to share supported data with EDDN",
                Checked = stagedEnabled,
            };

            var labelStatus = new Label
            {
                AutoSize = true,
                Location = new Point(20, 300),
                Text = pendingCount == 0
                    ? "Local retry queue: empty"
                    : $"Local retry queue: {pendingCount:N0} pending upload(s)",
            };

            var btnOk = new DrawButton
            {
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
                DrawBorder = true,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.Black,
                Location = new Point(466, 338),
                Size = new Size(88, 27),
                Text = "&OK",
            };
            btnOk.Click += ok_Click;

            var btnCancel = new DrawButton
            {
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
                DialogResult = DialogResult.Cancel,
                DrawBorder = true,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.Black,
                Location = new Point(560, 338),
                Size = new Size(88, 27),
                Text = "&Cancel",
            };
            btnCancel.Click += (_, _) => Close();

            AcceptButton = btnOk;
            CancelButton = btnCancel;
            Controls.AddRange([
                heading,
                disclosure,
                checkEnable,
                labelStatus,
                btnOk,
                btnCancel,
            ]);

            BaseForm.applyThemeWithCustomControls(this);
        }

        internal bool eddnUploadEnabled => checkEnable.Checked;

        private void ok_Click(object? sender, EventArgs e)
        {
            if (persistedEnabled
                && !checkEnable.Checked
                && pendingCount > 0
                && MessageBox.Show(
                    "Disabling EDDN sharing will delete all pending uploads when you save Settings. Continue?",
                    "Disable EDDN sharing?",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                return;
            }

            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
