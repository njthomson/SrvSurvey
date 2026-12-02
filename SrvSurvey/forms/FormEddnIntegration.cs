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
            ClientSize = new Size(660, 496);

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
                Size = new Size(620, 326),
                Text =
                    "SrvSurvey can share public game-world data with the Elite Dangerous Data Network (EDDN). "
                    + "Sharing is turned off by default until you explicitly opt in.\r\n\r\n"
                    + "What is sent: newly observed supported journal events (including organic Log/Sample scans "
                    + "with event-time surface coordinates when available) and the Market, Outfitting, Shipyard, "
                    + "Fleet Carrier Materials, and NavRoute companion files. Temporary Operations stations, "
                    + "localized strings, Commander-specific fields, and historical journal entries read at "
                    + "startup are excluded.\r\n\r\n"
                    + "Identity and accounts: EDDN does not require an account, API key, or login. SrvSurvey "
                    + "sends the active session's Commander name as EDDN's uploader identifier, and EDDN "
                    + "obfuscates it before relaying messages.\r\n\r\n"
                    + "Local retry queue: unsent messages are queued locally while EDDN is unreachable and "
                    + "deleted after delivery, permanent rejection, or when you disable sharing.\r\n\r\n"
                    + "Global scope and safety: this is a global setting for all Commander sessions. Uploads "
                    + "pause while multiple Elite clients are running because shared status and companion files "
                    + "cannot be attributed safely. Changes apply when you click Save in Settings.\r\n\r\n"
                    + "Enable EDDN uploads in only one application at a time—for example, SrvSurvey or EDMC—to "
                    + "avoid duplicate submissions.",
            };

            checkEnable = new CheckBox2
            {
                AutoSize = true,
                CheckColor = SystemColors.ControlText,
                LineColor = SystemColors.ActiveBorder,
                Location = new Point(20, 384),
                Text = "I choose to share supported data with EDDN",
                Checked = stagedEnabled,
            };

            var labelStatus = new Label
            {
                AutoSize = true,
                Location = new Point(20, 416),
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
                Location = new Point(466, 454),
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
                Location = new Point(560, 454),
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
