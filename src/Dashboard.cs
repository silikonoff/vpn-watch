using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VpnWatch
{
    internal sealed partial class WatchForm
    {
        private static readonly Color Surface = Color.FromArgb(26, 36, 47);
        private static readonly Color ControlSurface = Color.FromArgb(38, 51, 65);
        private static readonly Color Outline = Color.FromArgb(67, 84, 100);
        private static readonly Color Ink = Color.FromArgb(233, 243, 249);
        private static readonly Color Muted = Color.FromArgb(162, 181, 195);
        private readonly TableLayoutPanel dashboard = new TableLayoutPanel(), card = new TableLayoutPanel();
        private readonly TableLayoutPanel settingsPage = new TableLayoutPanel();
        private readonly Button settingsButton = new Button(), backButton = new Button();
        private readonly Label duration = new Label(), monitoring = new Label();
        private readonly PictureBox shield = new PictureBox();
        private readonly ToolTip toolTips = new ToolTip();
        private Color shieldColor;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int bytes);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = 1;
            if (DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(Handle, 19, ref dark, sizeof(int));
        }

        private static TableLayoutPanel Stack()
        {
            return new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Margin = Padding.Empty };
        }

        private static void Row(TableLayoutPanel panel, Control control, float height)
        {
            int index = panel.RowStyles.Count;
            panel.RowCount = index + 1;
            panel.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, height));
            panel.Controls.Add(control, 0, index);
        }

        private void StyleLabel(Label label, float size, FontStyle style, Color color, ContentAlignment align)
        {
            label.Dock = DockStyle.Fill;
            label.Font = new Font(Font.FontFamily, size, style);
            label.ForeColor = color;
            label.TextAlign = align;
            label.Margin = Padding.Empty;
        }

        private void BuildDashboard()
        {
            dashboard.Dock = DockStyle.Fill;
            dashboard.Padding = new Padding(12);
            dashboard.ColumnCount = 2;
            dashboard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 47));
            dashboard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 53));
            dashboard.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(dashboard);

            card.Dock = DockStyle.Fill;
            card.ColumnCount = 1;
            card.Padding = new Padding(12, 8, 12, 10);
            card.Margin = new Padding(0, 0, 6, 0);
            dashboard.Controls.Add(card, 0, 0);
            shield.Dock = DockStyle.Fill;
            shield.SizeChanged += delegate { shield.Invalidate(); };
            shield.Paint += DrawShield;
            Row(card, shield, 0);
            StyleLabel(status, 17, FontStyle.Bold, Ink, ContentAlignment.MiddleCenter);
            Row(card, status, 2 * status.Font.Height + 2);
            StyleLabel(duration, 13, FontStyle.Regular, Muted, ContentAlignment.MiddleCenter);
            Row(card, duration, 30);
            Row(card, new Panel { Dock = DockStyle.Fill, BackColor = Outline }, 2);
            StyleLabel(monitoring, 11, FontStyle.Regular, Ink, ContentAlignment.MiddleCenter);
            Row(card, monitoring, 37);
            SetupButton(watch, "Включить наблюдение");
            watch.Margin = new Padding(0, 7, 0, 0);
            watch.FlatAppearance.BorderSize = 0;
            watch.ForeColor = Surface;
            Row(card, watch, 42);

            var right = Stack();
            right.Padding = new Padding(6, 0, 0, 0);
            dashboard.Controls.Add(right, 1, 0);
            var header = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            StyleLabel(profileLabel, 11, FontStyle.Bold, Muted, ContentAlignment.MiddleLeft);
            SetupButton(refresh, "Обновить");
            refresh.Dock = DockStyle.Right;
            refresh.Width = 92;
            header.Controls.Add(profileLabel);
            header.Controls.Add(refresh);
            Row(right, header, 34);
            profiles.Dock = DockStyle.Fill;
            profiles.IntegralHeight = false;
            profiles.BorderStyle = BorderStyle.None;
            profiles.DrawMode = DrawMode.OwnerDrawFixed;
            profiles.ItemHeight = 29;
            profiles.AccessibleName = "VPN-профили. Пробел переключает наблюдение";
            profiles.BackColor = ControlSurface;
            profiles.ForeColor = Ink;
            profiles.DrawItem += DrawProfile;
            profiles.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                int index = profiles.IndexFromPoint(e.Location);
                if (e.Button == MouseButtons.Left && e.X < 27 && index >= 0 && index == profiles.SelectedIndex)
                    ToggleWatch();
            };
            profiles.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode != Keys.Space) return;
                e.SuppressKeyPress = true;
                ToggleWatch();
            };
            Row(right, profiles, 0);
            var profileRow = right.RowStyles[1];
            profileRow.SizeType = SizeType.Absolute;
            right.SizeChanged += delegate
            {
                int rows = Math.Max(3, Math.Min(8, (right.Height - 220) / profiles.ItemHeight));
                profileRow.Height = rows * profiles.ItemHeight + profiles.Margin.Vertical;
            };

            var actions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            actions.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            // Do not let the default preferred height of an empty Panel enlarge this row.
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            var linkAction = new Panel { Dock = DockStyle.Fill, Size = Size.Empty, Margin = new Padding(0, 3, 6, 3) };
            SetupButton(connect, "Подключить VPN");
            SetupButton(disconnect, "Отключить VPN");
            linkAction.Controls.Add(connect);
            linkAction.Controls.Add(disconnect);
            actions.Controls.Add(linkAction, 0, 0);
            SetupButton(settingsButton, "Настройки");
            settingsButton.Click += delegate { ShowSettingsPage(true); };
            actions.Controls.Add(settingsButton, 1, 0);
            Row(right, actions, 38);
            Row(right, new Panel { Dock = DockStyle.Fill, BackColor = Outline, Margin = new Padding(0, 7, 0, 0) }, 9);
            StyleLabel(historyGroup, 15, FontStyle.Bold, Ink, ContentAlignment.MiddleLeft);
            Row(right, historyGroup, 30);
            history.AccessibleName = "История событий VPN";
            history.DrawMode = DrawMode.OwnerDrawFixed;
            history.ItemHeight = 55;
            history.BackColor = Surface;
            history.ForeColor = Ink;
            history.BorderStyle = BorderStyle.None;
            history.HorizontalScrollbar = false;
            history.DrawItem += DrawHistoryItem;
            history.MouseMove += delegate(object sender, MouseEventArgs e)
            {
                int index = history.IndexFromPoint(e.Location);
                string entry = index < 0 ? "" : (string)history.Items[index];
                if (toolTips.GetToolTip(history) != entry) toolTips.SetToolTip(history, entry);
            };
            history.Items.AddRange(data.ReadHistory());
            Row(right, history, 0);

            StyleLabel(detail, 9, FontStyle.Regular, Muted, ContentAlignment.MiddleLeft);
            detail.AutoEllipsis = true;
            Row(right, detail, 40);
        }

        private void DrawProfile(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= profiles.Items.Count) return;
            var item = (Session)profiles.Items[e.Index];
            bool selected = (e.State & DrawItemState.Selected) != 0;
            using (var background = new SolidBrush(selected ? Outline : ControlSurface))
                e.Graphics.FillRectangle(background, e.Bounds);
            var box = new Rectangle(6, e.Bounds.Top + (e.Bounds.Height - 14) / 2, 14, 14);
            ControlPaint.DrawCheckBox(e.Graphics, box, item.Schedule.Watching ? ButtonState.Checked : ButtonState.Normal);
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            int width = Math.Min(138, e.Bounds.Width / 2);
            var state = new Rectangle(e.Bounds.Right - width - 5, e.Bounds.Top, width, e.Bounds.Height);
            var name = new Rectangle(26, state.Top, Math.Max(1, state.Left - 29), state.Height);
            string caption = item.Intervention.Length > 0 ? "Проверить" : item.StateText;
            Color color = item.Intervention.Length > 0 ? Color.Orange :
                item.Link == LinkState.Up ? Color.LightGreen : item.Schedule.Watching ? Color.Orange : Ink;
            TextRenderer.DrawText(e.Graphics, item.ToString(), e.Font, name, Ink, flags);
            TextRenderer.DrawText(e.Graphics, caption, e.Font, state, color, flags | TextFormatFlags.Right);
        }

        private void BuildSettingsPage()
        {
            settingsPage.Dock = DockStyle.Fill;
            settingsPage.ColumnCount = 1;
            settingsPage.Padding = new Padding(16, 10, 16, 10);
            settingsPage.Visible = false;
            Controls.Add(settingsPage);
            var title = new Label { Text = "Настройки" };
            StyleLabel(title, 21, FontStyle.Bold, Ink, ContentAlignment.MiddleLeft);
            Row(settingsPage, title, 39);
            var section = new Label { Text = "Интервалы, секунды" };
            StyleLabel(section, 13, FontStyle.Bold, Muted, ContentAlignment.MiddleLeft);
            Row(settingsPage, section, 30);
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 2, Padding = new Padding(8, 3, 8, 3), BackColor = ControlSurface };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            var values = WatchSettings.Load();
            AddTimer(grid, "Проверять каждые", poll, 1, 60, values.Poll, 0, 0);
            AddTimer(grid, "Ждать подключения", connectTimeout, 10, 600, values.Connect, 2, 0);
            AddTimer(grid, "Пауза после ошибки", retry, 1, 300, values.Retry, 0, 1);
            AddTimer(grid, "Максимальная пауза", maxRetry, 1, 600, values.MaxRetry, 2, 1);
            maxRetry.Minimum = retry.Value;
            Row(settingsPage, grid, 88);
            var login = new Label { Text = "При запуске" };
            StyleLabel(login, 13, FontStyle.Bold, Muted, ContentAlignment.BottomLeft);
            Row(settingsPage, login, 33);
            startup.Text = "Запускать в трее при входе в Windows";
            autoWatch.Text = "При запуске наблюдать за отмеченными VPN";
            startup.Checked = ReadStartup();
            autoWatch.Checked = data.StartMonitoring;
            startup.Dock = autoWatch.Dock = DockStyle.Fill;
            Row(settingsPage, startup, 32);
            Row(settingsPage, autoWatch, 32);
            Row(settingsPage, new Panel(), 0);
            var footer = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            string version = typeof(WatchForm).Assembly.GetName().Version.ToString(3);
            string prefix = "Версия " + version + "   ·   ";
            var about = new LinkLabel {
                Text = prefix + "GitHub", Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft, ForeColor = Muted,
                LinkColor = Color.LightSkyBlue, ActiveLinkColor = Ink
            };
            about.Links.Clear();
            about.Links.Add(prefix.Length, "GitHub".Length, "https://github.com/silikonoff/vpn-watch");
            about.LinkClicked += delegate(object sender, LinkLabelLinkClickedEventArgs e)
            {
                string url = (string)e.Link.LinkData;
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                catch (Win32Exception)
                {
                    MessageBox.Show(this, "Не удалось открыть браузер. Адрес проекта:\n" + url, Program.AppName,
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            };
            footer.Controls.Add(about);
            SetupButton(backButton, "Готово");
            backButton.Dock = DockStyle.Right;
            backButton.Width = 140;
            backButton.Click += delegate { ShowSettingsPage(false); };
            footer.Controls.Add(backButton);
            Row(settingsPage, footer, 40);
        }

        private void ShowSettingsPage(bool open)
        {
            if (!open) SaveSettings();
            settingsPage.Visible = open;
            dashboard.Visible = !open;
            if (open) poll.Focus();
            else settingsButton.Focus();
        }

        private void ApplyShieldState(Icon icon)
        {
            Color color = icon == connectedTrayIcon ? Color.MediumSeaGreen :
                icon == waitingTrayIcon ? Color.DarkOrange : Color.DodgerBlue;
            if (shieldColor == color) return;
            shieldColor = color;
            card.BackColor = Color.FromArgb(11 + color.R / 7, 19 + color.G / 7, 25 + color.B / 7);
            Color accent = ControlPaint.Light(color, .65f);
            duration.ForeColor = accent;
            watch.BackColor = accent;
            shield.Invalidate();
        }

        private void DrawShield(object sender, PaintEventArgs e)
        {
            float size = Math.Min(158f * e.Graphics.DpiX / 96f, Math.Min(shield.ClientSize.Width, shield.ClientSize.Height) * .87f);
            if (size <= 0) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TranslateTransform((shield.ClientSize.Width - size) / 2, (shield.ClientSize.Height - size) / 2);
            g.ScaleTransform(size / 64, size / 64);
            using (var shape = new GraphicsPath())
            using (var eye = new GraphicsPath())
            using (var fill = new LinearGradientBrush(new Rectangle(6, 0, 52, 62), ControlPaint.Light(shieldColor, .15f), ControlPaint.Dark(shieldColor, .15f), 90f))
            using (var outline = new Pen(ControlPaint.Light(shieldColor, .7f), 2))
            using (var pupil = new SolidBrush(Color.FromArgb(15, 38, 59)))
            {
                shape.AddLines(new[] { new Point(32, 3), new Point(56, 12), new Point(56, 28) });
                shape.AddBezier(56, 28, 56, 43, 48, 52, 32, 61);
                shape.AddBezier(32, 61, 16, 52, 8, 43, 8, 28);
                shape.AddLine(8, 28, 8, 12);
                shape.CloseFigure();
                g.FillPath(fill, shape);
                g.DrawPath(outline, shape);
                eye.AddBezier(13, 29, 23, 15, 41, 15, 51, 29);
                eye.AddBezier(51, 29, 41, 43, 23, 43, 13, 29);
                g.FillPath(Brushes.White, eye);
                g.FillEllipse(pupil, 25, 22, 14, 14);
                g.FillEllipse(Brushes.White, 32, 24, 4, 4);
            }
        }

        private void DrawHistoryItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            e.DrawBackground();
            string entry = (string)history.Items[e.Index];
            string[] parts = entry.Split(new[] { " · " }, 3, StringSplitOptions.None);
            string time = parts.Length > 1 ? parts[0] : "";
            string description = parts.Length > 1 ? parts[1] : entry;
            if (parts.Length == 3) time += "   ·   " + parts[2];
            bool selected = (e.State & DrawItemState.Selected) != 0;
            Rectangle b = e.Bounds;
            int middle = b.Top + b.Height / 2;
            int left = b.Left + 24;
            var flags = TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;
            Color dot = description.StartsWith("VPN восстановлен") || description == "VPN подключён" ? Color.MediumSeaGreen :
                description.StartsWith("Попытка") || description == "Связь потеряна" || description.StartsWith("Требуется") ? Color.Orange : Muted;
            using (var pen = new Pen(Outline))
            using (var brush = new SolidBrush(dot))
            {
                e.Graphics.DrawLine(pen, b.Left + 8, b.Top, b.Left + 8, b.Bottom);
                e.Graphics.FillEllipse(brush, b.Left + 4, middle - 4, 8, 8);
            }
            int width = Math.Max(1, b.Right - left - 3);
            TextRenderer.DrawText(e.Graphics, time, history.Font, new Rectangle(left, b.Top, width, b.Height / 2), selected ? e.ForeColor : Muted, flags);
            TextRenderer.DrawText(e.Graphics, description, history.Font, new Rectangle(left, middle, width, b.Height / 2), selected ? e.ForeColor : Ink, flags);
            e.DrawFocusRectangle();
        }
    }
}
