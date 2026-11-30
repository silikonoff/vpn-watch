using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace VpnWatch
{
    internal static class Program
    {
        internal const string AppName = "silik-vpn-watcher";

        [STAThread]
        private static void Main(string[] args)
        {
            bool startInTray = args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
            bool first;
            using (var instance = new Mutex(true, @"Local\VpnWatch.Desktop", out first))
            {
                if (!first)
                {
                    if (!startInTray)
                        MessageBox.Show(AppName + " уже запущен. Откройте приложение через значок в трее.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var form = new WatchForm())
                using (var context = new ApplicationContext())
                {
                    form.FormClosed += delegate { context.ExitThread(); };
                    EventHandler initialize = null;
                    initialize = async delegate
                    {
                        Application.Idle -= initialize;
                        await form.InitializeAsync(startInTray);
                    };
                    Application.Idle += initialize;
                    Application.Run(context);
                }
            }
        }
    }

    internal sealed class WatchSettings
    {
        private static readonly string FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VpnWatch", "timers.txt");
        public int Poll = 2, Connect = 120, Retry = 5, MaxRetry = 60;

        public static WatchSettings Load()
        {
            var settings = new WatchSettings();
            try
            {
                if (!File.Exists(FileName) || new FileInfo(FileName).Length > 256) return settings;
                string[] values = File.ReadAllLines(FileName);
                if (values.Length != 4) return settings;
                settings.Poll = Parse(values[0], 1, 60, 2);
                settings.Connect = Parse(values[1], 10, 600, 120);
                settings.Retry = Parse(values[2], 1, 300, 5);
                settings.MaxRetry = Parse(values[3], settings.Retry, 600, Math.Max(60, settings.Retry));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return settings;
        }

        private static int Parse(string value, int low, int high, int fallback)
        {
            int result;
            return Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result) && result >= low && result <= high ? result : fallback;
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileName));
            string temporary = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temporary, new[] { Poll, Connect, Retry, MaxRetry }.Select(x => x.ToString(CultureInfo.InvariantCulture)));
                if (File.Exists(FileName)) File.Replace(temporary, FileName, null);
                else File.Move(temporary, FileName);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    internal sealed class WatchForm : Form
    {
        private readonly ComboBox profiles = new ComboBox();
        private readonly Button refresh = new Button(), connect = new Button(), disconnect = new Button(), watch = new Button();
        private readonly Label status = new Label(), detail = new Label();
        private readonly NumericUpDown poll = new NumericUpDown(), connectTimeout = new NumericUpDown();
        private readonly NumericUpDown retry = new NumericUpDown(), maxRetry = new NumericUpDown();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer trayClock = new System.Windows.Forms.Timer { Interval = 1000 };
        private readonly CheckBox startup = new CheckBox(), autoWatch = new CheckBox();
        private readonly GroupBox historyGroup = new GroupBox { Text = "История событий", Dock = DockStyle.Fill };
        private readonly ListBox history = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
        private readonly WatchData data;
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly ContextMenuStrip trayMenu = new ContextMenuStrip();
        private readonly ToolStripLabel trayStatus = new ToolStripLabel();
        private readonly ToolStripMenuItem trayOpen = new ToolStripMenuItem("Открыть окно");
        private readonly ToolStripMenuItem trayStart = new ToolStripMenuItem("Включить наблюдение");
        private readonly ToolStripMenuItem trayStop = new ToolStripMenuItem("Выключить наблюдение");
        private readonly ToolStripMenuItem trayExit = new ToolStripMenuItem("Выход из программы");
        private readonly Icon windowIcon, idleTrayIcon, connectedTrayIcon, waitingTrayIcon;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly RetrySchedule schedule = new RetrySchedule();
        private LinkState? link;
        private Ras.DialAttempt pending;
        private long deadline;
        private long? connectedSince, outageSince;
        private int dialNumber;
        private string intervention = "";
        private bool busy, closing, exitRequested, settingsChanged;
        private string message = "Выберите профиль Windows. Наблюдение включается вручную.";

        public WatchForm(string dataDirectory = null)
        {
            data = new WatchData(dataDirectory ?? WatchData.DefaultDirectory);
            Text = Program.AppName;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(640, 525);
            MinimumSize = new Size(620, 545);
            Font = new Font("Segoe UI", 10);
            BackColor = Color.White;
            windowIcon = LoadIcon("Watcher.ico", SystemInformation.IconSize);
            Icon = windowIcon;
            Size traySize = SystemInformation.SmallIconSize;
            idleTrayIcon = LoadIcon("Watcher.ico", traySize);
            connectedTrayIcon = LoadIcon("WatcherConnected.ico", traySize);
            waitingTrayIcon = LoadIcon("WatcherWaiting.ico", traySize);
            tray.ContextMenuStrip = trayMenu;
            trayMenu.Items.AddRange(new ToolStripItem[] { trayStatus, new ToolStripSeparator(), trayStart, trayStop, trayOpen, new ToolStripSeparator(), trayExit });
            tray.MouseDoubleClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) RestoreWindow();
            };
            trayStart.Click += delegate { StartWatch(); };
            trayStop.Click += delegate { StopMonitoring(); };
            trayOpen.Click += delegate { RestoreWindow(); };
            tray.BalloonTipClicked += delegate { RestoreWindow(); };
            trayExit.Click += delegate { exitRequested = true; Close(); };

            var flow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(23, 17, 23, 16) };
            flow.RowStyles.Add(new RowStyle(SizeType.Absolute, 49));
            flow.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            flow.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
            flow.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
            flow.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
            flow.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            flow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(flow);

            var heading = new Label { Text = Program.AppName, Dock = DockStyle.Fill, Font = new Font(Font.FontFamily, 20, FontStyle.Bold), ForeColor = Color.FromArgb(25, 36, 52) };
            flow.Controls.Add(heading);
            var pick = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = Padding.Empty };
            pick.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
            pick.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pick.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 111));
            pick.Controls.Add(new Label { Text = "VPN-профиль", TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, 0);
            profiles.DropDownStyle = ComboBoxStyle.DropDownList;
            profiles.Dock = DockStyle.Fill;
            profiles.AccessibleName = "VPN-профиль";
            profiles.Margin = new Padding(0, 8, 8, 0);
            pick.Controls.Add(profiles, 1, 0);
            SetupButton(refresh, "Обновить");
            pick.Controls.Add(refresh, 2, 0);
            flow.Controls.Add(pick);

            var card = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(239, 245, 252), ColumnCount = 1, RowCount = 2, Padding = new Padding(12, 6, 10, 6), Margin = new Padding(0, 4, 0, 7) };
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            card.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            status.Dock = DockStyle.Fill;
            status.Font = new Font(Font.FontFamily, 11, FontStyle.Bold);
            detail.Dock = DockStyle.Fill;
            detail.ForeColor = Color.FromArgb(42, 60, 85);
            card.Controls.Add(status);
            card.Controls.Add(detail);
            flow.Controls.Add(card);

            var settings = WatchSettings.Load();
            var group = new GroupBox { Text = "Интервалы, секунды", Dock = DockStyle.Fill, Margin = new Padding(0, 1, 0, 4) };
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 2, Padding = new Padding(8, 1, 8, 4) };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 49));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 65));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 51));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 65));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            AddTimer(grid, "Проверять каждые", poll, 1, 60, settings.Poll, 0, 0);
            AddTimer(grid, "Ждать подключения", connectTimeout, 10, 600, settings.Connect, 2, 0);
            AddTimer(grid, "Пауза после ошибки", retry, 1, 300, settings.Retry, 0, 1);
            AddTimer(grid, "Максимальная пауза", maxRetry, 1, 600, settings.MaxRetry, 2, 1);
            maxRetry.Minimum = retry.Value;
            group.Controls.Add(grid);
            flow.Controls.Add(group);

            startup.Text = "Запускать в трее при входе в Windows";
            autoWatch.Text = "Сразу включать наблюдение за выбранным профилем";
            startup.Checked = ReadStartup();
            autoWatch.Checked = data.StartMonitoring;
            var options = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            startup.AutoSize = true;
            autoWatch.AutoSize = true;
            options.Controls.Add(startup);
            options.Controls.Add(autoWatch);
            flow.Controls.Add(options);

            history.AccessibleName = "История событий VPN";
            history.Items.AddRange(data.ReadHistory());
            historyGroup.Controls.Add(history);

            var buttons = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = Padding.Empty };
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 41));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 29));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
            SetupButton(watch, "Включить наблюдение");
            watch.BackColor = Color.FromArgb(25, 92, 167);
            watch.ForeColor = Color.White;
            watch.FlatStyle = FlatStyle.Flat;
            watch.FlatAppearance.BorderSize = 0;
            SetupButton(connect, "Подключить");
            SetupButton(disconnect, "Отключить");
            buttons.Controls.Add(watch, 0, 0);
            buttons.Controls.Add(connect, 1, 0);
            buttons.Controls.Add(disconnect, 2, 0);
            flow.Controls.Add(buttons);
            flow.Controls.Add(historyGroup);
            refresh.Click += async delegate { await RefreshProfiles(); };
            profiles.SelectedIndexChanged += delegate
            {
                if (busy) return;
                ResetProfileStatus();
                message = "Наблюдение можно включить для выбранного профиля.";
                SaveProfile();
                Poll();
            };
            profiles.SelectionChangeCommitted += delegate
            {
                if (!busy && Selected != null && !data.Matches(Selected)) SaveProfile();
            };
            startup.Click += delegate { ChangeStartup(); };
            autoWatch.Click += delegate
            {
                data.StartMonitoring = autoWatch.Checked;
                if (SaveProfile()) return;
                autoWatch.Checked = !autoWatch.Checked;
                data.StartMonitoring = autoWatch.Checked;
            };
            watch.Click += delegate { ToggleWatch(); };
            connect.Click += delegate { ConnectWithWindows(); };
            disconnect.Click += delegate { DisconnectSelected(); };
            poll.ValueChanged += delegate { timer.Interval = (int)poll.Value * 1000; settingsChanged = true; };
            connectTimeout.ValueChanged += delegate { settingsChanged = true; };
            retry.ValueChanged += delegate { maxRetry.Minimum = retry.Value; settingsChanged = true; };
            maxRetry.ValueChanged += delegate { settingsChanged = true; };
            timer.Interval = (int)poll.Value * 1000;
            timer.Tick += delegate { Poll(); };
            trayClock.Tick += delegate { RenderTrayStatus(); };
            FormClosing += HandleFormClosing;
            FormClosed += delegate
            {
                tray.Dispose();
                trayMenu.Dispose();
                idleTrayIcon.Dispose();
                connectedTrayIcon.Dispose();
                waitingTrayIcon.Dispose();
                windowIcon.Dispose();
                timer.Dispose();
                trayClock.Dispose();
            };
            Render();
        }

        internal async Task InitializeAsync(bool startInTray)
        {
            bool resumeMonitoring = data.StartMonitoring;
            if (startInTray) CreateHandle();
            else Show();
            tray.Visible = true;
            await RefreshProfiles();
            if (closing) return;
            timer.Start();
            if (!resumeMonitoring || !data.StartMonitoring) return;
            if (data.Matches(Selected)) StartWatch();
            else NotifyIntervention("Наблюдение не запущено", "Откройте окно и выберите VPN-профиль.");
        }

        private static Icon LoadIcon(string resource, Size size)
        {
            using (Stream source = typeof(WatchForm).Assembly.GetManifestResourceStream(resource))
            using (var icon = new Icon(source, size))
                return (Icon)icon.Clone();
        }

        private static void SetupButton(Button button, string title)
        {
            button.Text = title; button.Dock = DockStyle.Fill; button.Margin = new Padding(0, 5, 6, 5);
        }

        private static void AddTimer(TableLayoutPanel grid, string title, NumericUpDown control, int minimum, int maximum, int value, int x, int y)
        {
            control.Minimum = minimum; control.Maximum = maximum; control.Value = value;
            control.Margin = new Padding(0, 0, 7, 0);
            control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            control.AccessibleName = title;
            grid.Controls.Add(new Label { Text = title, TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, x, y);
            grid.Controls.Add(control, x + 1, y);
        }

        private VpnProfile Selected { get { return profiles.SelectedItem as VpnProfile; } }

        private bool SaveProfile()
        {
            try
            {
                data.SavePreferences(Selected);
                return true;
            }
            catch (IOException ex) { ShowSettingsError(ex); }
            catch (UnauthorizedAccessException ex) { ShowSettingsError(ex); }
            return false;
        }

        private bool ReadStartup()
        {
            try { return WindowsStartup.IsEnabled(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (SecurityException) { }
            return false;
        }

        private void ChangeStartup()
        {
            try
            {
                WindowsStartup.SetEnabled(startup.Checked, Application.ExecutablePath);
                return;
            }
            catch (IOException ex) { ShowSettingsError(ex); }
            catch (UnauthorizedAccessException ex) { ShowSettingsError(ex); }
            catch (SecurityException ex) { ShowSettingsError(ex); }
            startup.Checked = ReadStartup();
        }

        private void ShowSettingsError(Exception error)
        {
            MessageBox.Show(this, "Не удалось сохранить настройку. " + error.Message, Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void ResetProfileStatus()
        {
            link = null;
            connectedSince = null;
            intervention = "";
        }

        private async Task RefreshProfiles()
        {
            if (busy || schedule.Watching || pending != null) return;
            busy = true;
            Render();
            try
            {
                List<VpnProfile> items = await Task.Run(() => Ras.Profiles());
                if (closing) return;
                ResetProfileStatus();
                profiles.Items.Clear();
                foreach (VpnProfile item in items) profiles.Items.Add(item);
                var matches = items.Where(data.Matches).Take(2).ToList();
                if (matches.Count == 1) profiles.SelectedItem = matches[0];
                else if (items.Count > 0 && !data.HasProfile && !data.StartMonitoring)
                    profiles.SelectedIndex = 0;

                if (items.Count == 0)
                    message = "Windows не нашла VPN-профилей. Добавьте профиль в параметрах Windows и обновите список.";
                else if (Selected == null)
                {
                    message = "Сохранённый VPN-профиль недоступен. Выберите профиль Windows.";
                    intervention = "Выберите VPN-профиль";
                }
                else message = "Подключите VPN или сразу включите наблюдение, если вход уже сохранён в Windows.";
            }
            catch (Exception ex) { message = "Не удалось получить список профилей. " + ex.Message; }
            finally
            {
                busy = false;
                if (!closing) Poll();
            }
        }

        private void ToggleWatch()
        {
            if (schedule.Watching) StopMonitoring();
            else StartWatch();
        }

        private void StartWatch()
        {
            if (Selected == null || busy || closing || schedule.Watching) return;
            if (!data.Matches(Selected)) SaveProfile();
            schedule.Start(clock.ElapsedMilliseconds);
            intervention = "";
            RecordEvent("Наблюдение включено");
            trayClock.Start();
            message = "После обрыва приложение переподключит этот профиль.";
            Poll();
        }

        private void StopMonitoring()
        {
            if (busy || closing || !schedule.Watching) return;
            StopWatch("Наблюдение выключено. Подключённый туннель оставлен открытым.");
            Render();
        }

        private void StopWatch(string reason, string historyEvent = "Наблюдение выключено")
        {
            if (schedule.Watching) RecordEvent(historyEvent);
            schedule.Stop();
            trayClock.Stop();
            outageSince = null;
            dialNumber = 0;
            message = reason;
            if (pending == null) return;
            Ras.DialAttempt attempt = pending;
            pending = null;
            try { attempt.Cancel(true); }
            catch (Exception ex) { message = reason + " Windows не подтвердила отмену попытки: " + ex.Message; }
        }

        private void ConnectWithWindows()
        {
            VpnProfile profile = Selected;
            if (busy || profile == null || link != LinkState.Down || pending != null) return;
            busy = true;
            Render();
            try { message = Ras.ConnectWithDialog(profile, Handle) ? "Windows подключила профиль." : "Подключение отменено."; }
            catch (Exception ex) { message = ex.Message; }
            finally { busy = false; Poll(); }
        }

        private void DisconnectSelected()
        {
            VpnProfile profile = Selected;
            if (busy || profile == null) return;
            StopWatch("Наблюдение выключено. Windows отключает выбранный VPN.");
            try { Ras.Disconnect(profile); }
            catch (Exception ex) { message = ex.Message; }
            Poll();
        }

        private void Poll()
        {
            VpnProfile profile = Selected;
            if (busy || closing) return;
            if (profile == null) { link = null; Render(); return; }
            long now = clock.ElapsedMilliseconds;
            try
            {
                ObserveLink(Ras.State(profile), now);
                if (pending != null)
                {
                    long result = pending.Result;
                    if (result == 0 || (result < 0 && link == LinkState.Up))
                    {
                        pending.Forget(); pending = null;
                        schedule.Reset(now);
                        message = link == LinkState.Up ? "VPN переподключён." : "Windows завершила попытку. Проверяется состояние VPN.";
                        return;
                    }
                    else if (result > 0 || now >= deadline)
                    {
                        Ras.DialAttempt attempt = pending;
                        pending = null;
                        try { attempt.Cancel(result < 0); }
                        catch (Exception ex)
                        {
                            PauseWatch("Не удалось отменить попытку", ex.Message);
                            return;
                        }
                        uint code = result > 0 ? (uint)result : 1460;
                        RetryAfter(now, code, result > 0 ? Ras.ErrorText(code) : "Windows не завершила подключение за заданное время.");
                        return;
                    }
                    else return;
                }

                if (link == LinkState.Up) schedule.Reset(now);
                if (schedule.ShouldDial(link.Value, pending != null, now))
                {
                    dialNumber++;
                    RecordEvent("Попытка подключения №" + dialNumber);
                    try
                    {
                        pending = Ras.StartDial(profile);
                        deadline = clock.ElapsedMilliseconds + (long)connectTimeout.Value * 1000;
                        message = "Идёт переподключение. Повторная попытка дождётся результата Windows.";
                    }
                    catch (RasFailure ex) { RetryAfter(now, ex.Code, ex.Message); }
                }
            }
            catch (Exception ex)
            {
                link = null;
                message = "Не удалось проверить состояние VPN. " + ex.Message;
            }
            finally { Render(); }
        }

        private void ObserveLink(LinkState current, long now)
        {
            link = current;
            if (current == LinkState.Up)
            {
                if (!connectedSince.HasValue)
                {
                    connectedSince = now;
                    if (schedule.Watching)
                    {
                        if (outageSince.HasValue)
                            RecordEvent("VPN восстановлен, перерыв " + ShortDuration(now - outageSince.Value));
                        else RecordEvent("VPN подключён");
                        message = "VPN подключён.";
                    }
                }
                outageSince = null;
                dialNumber = 0;
            }
            else if (connectedSince.HasValue)
            {
                connectedSince = null;
                if (schedule.Watching)
                {
                    outageSince = now;
                    RecordEvent("Связь потеряна");
                }
            }
        }

        private void RecordEvent(string description)
        {
            string entry = DateTime.Now.ToString("dd.MM HH:mm:ss", CultureInfo.InvariantCulture) + " · " + description;
            if (Selected != null) entry += " · " + SingleLine(Selected.ToString());
            history.Items.Insert(0, entry);
            if (history.Items.Count > WatchData.HistoryLimit) history.Items.RemoveAt(WatchData.HistoryLimit);
            try
            {
                data.SaveHistory(history.Items.Cast<string>());
                historyGroup.Text = "История событий";
            }
            catch (IOException) { historyGroup.Text = "История событий · запись недоступна"; }
            catch (UnauthorizedAccessException) { historyGroup.Text = "История событий · запись недоступна"; }
        }

        private void RetryAfter(long now, uint code, string reason)
        {
            if (RetrySchedule.MustPause(code))
            {
                PauseWatch(InterventionAction(code), reason);
                return;
            }
            schedule.Failed(now, (int)retry.Value, (int)maxRetry.Value);
            message = reason;
        }

        private static string InterventionAction(uint code)
        {
            switch (code)
            {
                case RasFailure.NoSavedPassword:
                case 645: case 646: case 647: case 648: case 649: case 691: case 709:
                    return "Проверьте вход в Windows";
                case 0x80090322: case 0x80090325: case 0x80090328:
                case 0x800B0101: case 0x800B0109: case 0x800B010F:
                    return "Проверьте сертификат VPN";
                case 623:
                    return "Проверьте VPN-профиль";
                default:
                    return "Откройте окно для подробностей";
            }
        }

        private void PauseWatch(string action, string reason)
        {
            StopWatch("Наблюдение приостановлено. " + reason, "Требуется вмешательство. " + action);
            intervention = action;
            NotifyIntervention("Наблюдение остановлено", action + ".");
        }

        private void NotifyIntervention(string title, string text)
        {
            tray.BalloonTipTitle = title;
            tray.BalloonTipText = text;
            tray.BalloonTipIcon = ToolTipIcon.Warning;
            tray.ShowBalloonTip(7000);
        }

        private static string ShortDuration(long milliseconds)
        {
            long seconds = milliseconds / 1000;
            if (seconds >= 3600) return (seconds / 3600) + " ч " + (seconds / 60 % 60) + " мин";
            if (seconds >= 60) return (seconds / 60) + " мин";
            return seconds + " с";
        }

        private string TraySummary(long now)
        {
            if (intervention.Length != 0) return intervention;
            if (Selected == null) return busy ? "Чтение VPN-профилей" : "Выберите VPN-профиль";
            if (!schedule.Watching) return "Наблюдение выключено";
            if (!link.HasValue) return "Windows не сообщила состояние";
            if (link == LinkState.Up) return "Подключён " + ShortDuration(now - connectedSince.GetValueOrDefault(now));
            if (pending != null || link == LinkState.Connecting) return "Идёт подключение";
            if (link == LinkState.Disconnecting) return "Windows отключает VPN";
            long remaining = schedule.Due - now;
            if (remaining > 0) return "Повтор через " + ((remaining + 999) / 1000) + " с";
            return "Ожидание проверки VPN";
        }

        private static string SingleLine(string text)
        {
            return text.Replace('\r', ' ').Replace('\n', ' ');
        }

        private void RenderTrayStatus()
        {
            string summary = TraySummary(clock.ElapsedMilliseconds);
            string name = Selected == null ? "" : SingleLine(Selected.ToString());
            // .NET Framework NotifyIcon.Text is limited to 63 UTF-16 code units.
            const string separator = " · ";
            int available = 63 - separator.Length - summary.Length;
            if (available < 2) name = "";
            else if (name.Length > available)
            {
                int length = available - 1;
                if (Char.IsHighSurrogate(name[length - 1])) length--;
                name = name.Substring(0, length) + "…";
            }
            string text = name.Length == 0 ? summary : name + separator + summary;
            if (tray.Text != text) tray.Text = text;
            if (trayStatus.Text != text) trayStatus.Text = text;
        }

        private void Render()
        {
            bool selected = Selected != null;
            profiles.Enabled = !busy && !schedule.Watching && pending == null;
            refresh.Enabled = profiles.Enabled;
            autoWatch.Enabled = !busy && (selected || autoWatch.Checked);
            watch.Enabled = selected && !busy;
            watch.Text = schedule.Watching ? "Остановить наблюдение" : "Включить наблюдение";
            connect.Enabled = !busy && selected && link == LinkState.Down && pending == null && !schedule.Watching;
            disconnect.Enabled = !busy && selected && (pending != null || (link.HasValue && link != LinkState.Down));
            string state = !selected || !link.HasValue ? "Состояние неизвестно" :
                link == LinkState.Up ? "Подключён" : pending != null || link == LinkState.Connecting ? "Подключается" :
                link == LinkState.Disconnecting ? "Отключается" : "Отключён";
            status.Text = state + (schedule.Watching ? "  ·  Наблюдение включено" : "  ·  Наблюдение выключено");
            RenderTrayStatus();
            Icon currentTrayIcon = idleTrayIcon;
            if (schedule.Watching)
                currentTrayIcon = link == LinkState.Up ? connectedTrayIcon : waitingTrayIcon;
            if (tray.Icon != currentTrayIcon) tray.Icon = currentTrayIcon;
            trayStart.Enabled = watch.Enabled && !schedule.Watching;
            trayStop.Enabled = watch.Enabled && schedule.Watching;
            trayExit.Enabled = !busy;
            status.ForeColor = link == LinkState.Up ? Color.FromArgb(18, 101, 66) : Color.FromArgb(25, 44, 73);
            long waitMs = schedule.Due - clock.ElapsedMilliseconds;
            detail.Text = message + (schedule.Watching && pending == null && link == LinkState.Down && waitMs > 0 ?
                " Следующая попытка через " + ((waitMs + 999) / 1000) + " с." : "");
        }

        private void RestoreWindow()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        private void HandleFormClosing(object sender, FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing && !exitRequested)
            {
                e.Cancel = true;
                SaveSettings();
                Hide();
                return;
            }
            closing = true;
            timer.Stop();
            StopWatch("");
            tray.Visible = false;
            SaveSettings();
        }

        private void SaveSettings()
        {
            if (!settingsChanged) return;
            try
            {
                new WatchSettings { Poll = (int)poll.Value, Connect = (int)connectTimeout.Value, Retry = (int)retry.Value, MaxRetry = (int)maxRetry.Value }.Save();
                settingsChanged = false;
            }
            catch (IOException ex) { MessageBox.Show(this, "Не удалось сохранить интервалы. " + ex.Message, Text); }
            catch (UnauthorizedAccessException ex) { MessageBox.Show(this, "Не удалось сохранить интервалы. " + ex.Message, Text); }
        }
    }
}
