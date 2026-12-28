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
        internal const string AppName = "VpnWatcher";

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

    internal sealed partial class WatchForm : Form
    {
        private readonly ListBox profiles = new ListBox();
        private readonly Label profileLabel = new Label();
        private readonly Button refresh = new Button(), connect = new Button(), disconnect = new Button(), watch = new Button();
        private readonly Label status = new Label(), detail = new Label();
        private readonly NumericUpDown poll = new NumericUpDown(), connectTimeout = new NumericUpDown();
        private readonly NumericUpDown retry = new NumericUpDown(), maxRetry = new NumericUpDown();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer trayClock = new System.Windows.Forms.Timer { Interval = 1000 };
        private readonly CheckBox startup = new CheckBox(), autoWatch = new CheckBox();
        private readonly Label historyGroup = new Label { Text = "История событий", Dock = DockStyle.Fill };
        private readonly ListBox history = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
        private readonly WatchData data;
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly ContextMenuStrip trayMenu = new ContextMenuStrip();
        private readonly ToolStripLabel trayStatus = new ToolStripLabel();
        private readonly ToolStripMenuItem trayProfiles = new ToolStripMenuItem("VPN-профили");
        private readonly ToolStripMenuItem trayOpen = new ToolStripMenuItem("Открыть окно");
        private readonly ToolStripMenuItem trayStart = new ToolStripMenuItem("Включить наблюдение");
        private readonly ToolStripMenuItem trayStop = new ToolStripMenuItem("Выключить наблюдение");
        private readonly ToolStripMenuItem trayExit = new ToolStripMenuItem("Выход из программы");
        private readonly Icon windowIcon, idleTrayIcon, connectedTrayIcon, waitingTrayIcon;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private sealed class Session
        {
            public VpnProfile Profile;
            public readonly RetrySchedule Schedule = new RetrySchedule();
            public LinkState? Link;
            public Ras.DialAttempt Pending;
            public long Deadline;
            public long? ConnectedSince, OutageSince;
            public int DialNumber;
            public string Intervention = "";
            public string Message = "Отметьте VPN для автоматического переподключения.";
            public bool ManualDial;

            public string StateText
            {
                get
                {
                    if (!Link.HasValue) return "Неизвестно";
                    if (Link == LinkState.Up) return "Подключён";
                    if (Pending != null || Link == LinkState.Connecting) return "Подключается";
                    return Link == LinkState.Disconnecting ? "Отключается" : "Отключён";
                }
            }

            public override string ToString() { return Profile.ToString(); }
        }

        private readonly List<Session> sessions = new List<Session>();
        private bool busy, closing, exitRequested, settingsChanged;
        private string message = "Чтение VPN-профилей";

        public WatchForm(string dataDirectory = null)
        {
            data = new WatchData(dataDirectory ?? WatchData.DefaultDirectory);
            Text = Program.AppName;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;
            Font = new Font("Segoe UI", 10);
            MinimumSize = SizeFromClientSize(new Size(552, 336));
            ClientSize = new Size(780, 500);
            BackColor = Surface;
            ForeColor = Ink;
            windowIcon = LoadIcon("Watcher.ico", SystemInformation.IconSize);
            Icon = windowIcon;
            Size traySize = SystemInformation.SmallIconSize;
            idleTrayIcon = LoadIcon("Watcher.ico", traySize);
            connectedTrayIcon = LoadIcon("WatcherConnected.ico", traySize);
            waitingTrayIcon = LoadIcon("WatcherWaiting.ico", traySize);
            tray.ContextMenuStrip = trayMenu;
            trayMenu.Items.AddRange(new ToolStripItem[] { trayStatus, new ToolStripSeparator(), trayProfiles, trayStart, trayStop, trayOpen, new ToolStripSeparator(), trayExit });
            trayMenu.Opening += delegate
            {
                foreach (var old in trayProfiles.DropDownItems.Cast<ToolStripItem>().ToArray()) old.Dispose();
                foreach (var item in sessions)
                {
                    string state = item.Intervention.Length > 0 ? item.Intervention : item.StateText;
                    var entry = new ToolStripMenuItem(SingleLine(item.ToString()).Replace("&", "&&") + " · " + state);
                    entry.Checked = item.Schedule.Watching;
                    entry.Click += delegate
                    {
                        if (busy || !sessions.Contains(item)) return;
                        profiles.SelectedItem = item;
                        SetWatch(item, !item.Schedule.Watching);
                    };
                    trayProfiles.DropDownItems.Add(entry);
                }
            };
            tray.MouseDoubleClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) RestoreWindow();
            };
            trayStart.Click += delegate { SetWatch(Selected, true); };
            trayStop.Click += delegate { SetWatch(Selected, false); };
            trayOpen.Click += delegate { RestoreWindow(); };
            tray.BalloonTipClicked += delegate { RestoreWindow(); };
            trayExit.Click += delegate { exitRequested = true; Close(); };

            BuildDashboard();
            BuildSettingsPage();
            refresh.Click += async delegate { await RefreshProfiles(); };
            profiles.SelectedIndexChanged += delegate
            {
                if (busy) return;
                SaveProfile();
                Render();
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
                toolTips.Dispose();
            };
            Render();
        }

        internal async Task InitializeAsync(bool startInTray)
        {
            if (startInTray) CreateHandle();
            else Show();
            tray.Visible = true;
            await RefreshProfiles();
            if (closing) return;
            timer.Start();
            trayClock.Start();
        }

        private static Icon LoadIcon(string resource, Size size)
        {
            using (Stream source = typeof(WatchForm).Assembly.GetManifestResourceStream(resource))
            using (var icon = new Icon(source, size))
                return (Icon)icon.Clone();
        }

        private static void SetupButton(Button button, string title)
        {
            button.Text = title;
            button.Dock = DockStyle.Fill;
            button.FlatStyle = FlatStyle.Flat;
            button.BackColor = ControlSurface;
            button.ForeColor = Ink;
            button.FlatAppearance.BorderColor = Outline;
            button.Margin = new Padding(0, 3, 6, 3);
        }

        private static void AddTimer(TableLayoutPanel grid, string title, NumericUpDown control, int minimum, int maximum, int value, int x, int y)
        {
            control.BackColor = ControlSurface;
            control.ForeColor = Ink;
            control.Minimum = minimum; control.Maximum = maximum; control.Value = value;
            control.Margin = new Padding(0, 0, 7, 0);
            control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            control.AccessibleName = title;
            grid.Controls.Add(new Label { Text = title, TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, x, y);
            grid.Controls.Add(control, x + 1, y);
        }

        private Session Selected { get { return profiles.SelectedItem as Session; } }

        private bool SaveProfile(IEnumerable<string> targets = null)
        {
            try
            {
                if (targets == null && !data.HasTargetList && data.StartMonitoring)
                    targets = sessions.Where(x => x.Schedule.Watching).Select(x => WatchData.Key(x.Profile));
                data.SavePreferences(Selected == null ? null : Selected.Profile, targets);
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

        private async Task RefreshProfiles()
        {
            if (busy || closing) return;
            busy = true;
            Render();
            try
            {
                var items = await Task.Run(() => Ras.Profiles());
                if (closing) return;
                var previous = sessions.ToDictionary(x => WatchData.Key(x.Profile), StringComparer.OrdinalIgnoreCase);
                var unique = items.GroupBy(WatchData.Key, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Count() == 1).Select(group => group.First()).ToList();
                var next = new List<Session>();
                foreach (var profile in unique)
                {
                    string key = WatchData.Key(profile);
                    Session item;
                    if (!previous.TryGetValue(key, out item)) item = new Session();
                    previous.Remove(key);
                    item.Profile = profile;
                    next.Add(item);
                }
                foreach (var removed in previous.Values)
                    StopWatch(removed, "", "Профиль недоступен");
                var added = next.Except(sessions).ToList();
                sessions.Clear();
                sessions.AddRange(next);
                profiles.BeginUpdate();
                try
                {
                    profiles.Items.Clear();
                    profiles.Items.AddRange(next.ToArray());
                    profiles.SelectedItem = next.FirstOrDefault(x => data.Matches(x.Profile));
                    if (Selected == null && !data.HasProfile && next.Count > 0) profiles.SelectedIndex = 0;
                }
                finally { profiles.EndUpdate(); }
                message = next.Count == 0 ? "Добавьте VPN в Windows и обновите список." :
                    "Сохранённый профиль недоступен. Выберите строку в списке.";
                if (data.StartMonitoring)
                {
                    foreach (var item in added)
                    {
                        bool resume = data.HasTargetList ? data.Targets.Contains(WatchData.Key(item.Profile)) : data.Matches(item.Profile);
                        if (resume) StartWatch(item);
                    }
                    int expected = data.HasTargetList ? data.Targets.Count : 1;
                    if (expected > next.Count(x => x.Schedule.Watching || x.Intervention.Length > 0))
                        NotifyIntervention("VPN-профиль недоступен", "Проверьте список подключений в VpnWatcher.");
                }
            }
            catch (Exception ex)
            {
                message = "Не удалось получить список профилей. " + ex.Message;
                NotifyIntervention("Ошибка обновления", message);
            }
            finally
            {
                busy = false;
                if (!closing) Poll();
            }
        }

        private void ToggleWatch()
        {
            if (Selected != null) SetWatch(Selected, !Selected.Schedule.Watching);
        }

        private void SetWatch(Session item, bool enabled)
        {
            if (item == null || busy || closing || item.Schedule.Watching == enabled) return;
            if (enabled) StartWatch(item);
            else StopWatch(item, "Наблюдение выключено. Соединение сохранено.");
            SaveTargets();
            Poll();
        }

        private void SaveTargets()
        {
            SaveProfile(sessions.Where(x => x.Schedule.Watching).Select(x => WatchData.Key(x.Profile)));
        }

        private void StartWatch(Session item)
        {
            item.Schedule.Start(clock.ElapsedMilliseconds);
            item.Intervention = "";
            RecordEvent(item, "Наблюдение включено");
            item.Message = "После обрыва приложение переподключит этот профиль.";
        }

        private void StopWatch(Session item, string reason, string historyEvent = "Наблюдение выключено")
        {
            if (item.Schedule.Watching) RecordEvent(item, historyEvent);
            item.Schedule.Stop();
            item.OutageSince = null;
            item.DialNumber = 0;
            item.Message = reason;
            if (item.Pending == null) return;
            Ras.DialAttempt attempt = item.Pending;
            item.Pending = null;
            try { attempt.Cancel(true); }
            catch (Exception ex) { item.Message = reason + " Windows не подтвердила отмену попытки: " + ex.Message; }
        }

        private void ConnectWithWindows()
        {
            var item = Selected;
            if (busy || item == null || item.Link != LinkState.Down || item.Schedule.Watching) return;
            busy = true;
            item.ManualDial = true;
            Render();
            try { item.Message = Ras.ConnectWithDialog(item.Profile, Handle) ? "Windows подключила профиль." : "Подключение отменено."; }
            catch (Exception ex) { item.Message = ex.Message; }
            finally { item.ManualDial = false; busy = false; Poll(); }
        }

        private void DisconnectSelected()
        {
            var item = Selected;
            if (busy || item == null) return;
            if (item.Schedule.Watching)
            {
                StopWatch(item, "Наблюдение выключено.");
                SaveTargets();
            }
            item.Message = "Windows отключает выбранный VPN.";
            try { Ras.Disconnect(item.Profile); }
            catch (Exception ex) { item.Message = ex.Message; }
            Poll();
        }

        private void Poll()
        {
            if (closing) return;
            foreach (var item in sessions)
                if (!item.ManualDial) PollProfile(item);
            Render();
        }

        private void PollProfile(Session item)
        {
            var profile = item.Profile;
            long now = clock.ElapsedMilliseconds;
            try
            {
                ObserveLink(item, Ras.State(profile), now);
                if (item.Pending != null)
                {
                    long result = item.Pending.Result;
                    if (result == 0 || (result < 0 && item.Link == LinkState.Up))
                    {
                        item.Pending.Forget(); item.Pending = null;
                        item.Schedule.Reset(now);
                        item.Message = item.Link == LinkState.Up ? "VPN переподключён." : "Windows завершила попытку. Проверяется состояние VPN.";
                        return;
                    }
                    else if (result > 0 || now >= item.Deadline)
                    {
                        Ras.DialAttempt attempt = item.Pending;
                        item.Pending = null;
                        try { attempt.Cancel(result < 0); }
                        catch (Exception ex)
                        {
                            PauseWatch(item, "Не удалось отменить попытку", ex.Message);
                            return;
                        }
                        uint code = result > 0 ? (uint)result : 1460;
                        RetryAfter(item, now, code, result > 0 ? Ras.ErrorText(code) : "Windows не завершила подключение за заданное время.");
                        return;
                    }
                    else return;
                }

                if (item.Link == LinkState.Up) item.Schedule.Reset(now);
                if (item.Schedule.ShouldDial(item.Link.Value, item.Pending != null, now))
                {
                    item.DialNumber++;
                    RecordEvent(item, "Попытка подключения №" + item.DialNumber);
                    try
                    {
                        item.Pending = Ras.StartDial(profile);
                        item.Deadline = clock.ElapsedMilliseconds + (long)connectTimeout.Value * 1000;
                        item.Message = "Идёт переподключение. Повторная попытка дождётся результата Windows.";
                    }
                    catch (RasFailure ex) { RetryAfter(item, now, ex.Code, ex.Message); }
                }
            }
            catch (Exception ex)
            {
                item.Link = null;
                item.Message = "Не удалось проверить состояние VPN. " + ex.Message;
            }

        }

        private void ObserveLink(Session item, LinkState current, long now)
        {
            item.Link = current;
            if (current == LinkState.Up)
            {
                if (item.Intervention.Length > 0)
                {
                    item.Intervention = "";
                    item.Message = "VPN подключён. Наблюдение выключено.";
                }
                if (!item.ConnectedSince.HasValue)
                {
                    item.ConnectedSince = now;
                    if (item.Schedule.Watching)
                    {
                        if (item.OutageSince.HasValue)
                            RecordEvent(item, "VPN восстановлен, перерыв " + ShortDuration(now - item.OutageSince.Value));
                        else RecordEvent(item, "VPN подключён");
                        item.Message = "VPN подключён.";
                    }
                }
                item.OutageSince = null;
                item.DialNumber = 0;
            }
            else if (item.ConnectedSince.HasValue)
            {
                item.ConnectedSince = null;
                if (item.Schedule.Watching)
                {
                    item.OutageSince = now;
                    RecordEvent(item, "Связь потеряна");
                }
            }
        }

        private void RecordEvent(Session item, string description)
        {
            string entry = DateTime.Now.ToString("dd.MM HH:mm:ss", CultureInfo.InvariantCulture) + " · " + description;
            entry += " · " + SingleLine(item.ToString());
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

        private void RetryAfter(Session item, long now, uint code, string reason)
        {
            if (RetrySchedule.MustPause(code))
            {
                PauseWatch(item, InterventionAction(code), reason);
                return;
            }
            item.Schedule.Failed(now, (int)retry.Value, (int)maxRetry.Value);
            item.Message = reason;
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

        private void PauseWatch(Session item, string action, string reason)
        {
            StopWatch(item, "Наблюдение приостановлено. " + reason, "Требуется вмешательство. " + action);
            item.Intervention = action;
            NotifyIntervention("Наблюдение остановлено", item + " · " + action + ".");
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

        private string TraySummary(Session item, long now)
        {
            if (item.Intervention.Length != 0) return item.Intervention;
            if (!item.Schedule.Watching) return "Наблюдение выключено";
            if (!item.Link.HasValue) return "Windows не сообщила состояние";
            if (item.Link == LinkState.Up) return "Подключён " + ShortDuration(now - item.ConnectedSince.GetValueOrDefault(now));
            if (item.Pending != null || item.Link == LinkState.Connecting) return "Идёт подключение";
            if (item.Link == LinkState.Disconnecting) return "Windows отключает VPN";
            long remaining = item.Schedule.Due - now;
            if (remaining > 0) return "Повтор через " + ((remaining + 999) / 1000) + " с";
            return "Ожидание проверки VPN";
        }

        private static string SingleLine(string text)
        {
            return text.Replace('\r', ' ').Replace('\n', ' ');
        }

        private void RenderTrayStatus()
        {
            long now = clock.ElapsedMilliseconds;
            var active = sessions.Where(x => x.Schedule.Watching).ToList();
            var selected = Selected;
            duration.Text = selected == null ? "" : selected.Link == LinkState.Up && selected.ConnectedSince.HasValue
                ? ShortDuration(now - selected.ConnectedSince.Value) : selected.Schedule.Watching ? TraySummary(selected, now) : "";
            int up = active.Count(x => x.Link == LinkState.Up);
            int errors = sessions.Count(x => x.Intervention.Length > 0);
            var focus = active.Count == 1 ? active[0] : selected;
            string name = focus == null ? "" : SingleLine(focus.ToString());
            string summary = focus == null ? "Выберите VPN-профиль" : TraySummary(focus, now);
            if (active.Count > 1 || errors > 0)
            {
                name = "";
                summary = active.Count == 0 ? "Наблюдение остановлено" : "VPN подключено " + up + " из " + active.Count;
                if (errors > 0) summary += " · требуют внимания " + errors;
            }
            Icon icon = active.Count == 0 ? idleTrayIcon :
                up == active.Count && errors == 0 ? connectedTrayIcon : waitingTrayIcon;
            if (tray.Icon != icon) tray.Icon = icon;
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
            var item = Selected;
            bool watching = item != null && item.Schedule.Watching;
            profiles.Enabled = refresh.Enabled = !busy;
            profileLabel.Text = "Наблюдение " + sessions.Count(x => x.Schedule.Watching) + " / " + sessions.Count;
            profiles.Invalidate();
            autoWatch.Enabled = !busy && (sessions.Any(x => x.Schedule.Watching) || autoWatch.Checked || data.Targets.Count > 0);
            watch.Enabled = item != null && !busy;
            watch.Text = watching ? "Остановить наблюдение" : "Включить наблюдение";
            bool offerDisconnect = item != null && (item.Pending != null || (item.Link.HasValue && item.Link != LinkState.Down));
            connect.Enabled = !busy && item != null && item.Link == LinkState.Down && !watching;
            disconnect.Enabled = !busy && offerDisconnect;
            connect.Visible = !offerDisconnect;
            disconnect.Visible = offerDisconnect;
            status.Text = item == null ? "Выберите профиль" : item.StateText;
            monitoring.Text = watching ? "●   Наблюдение включено" : "○   Наблюдение выключено";
            RenderTrayStatus();
            trayProfiles.Enabled = !busy && sessions.Count > 0;
            trayStart.Enabled = watch.Enabled && !watching;
            trayStop.Enabled = watch.Enabled && watching;
            string suffix = item == null ? "" : " · " + SingleLine(item.ToString()).Replace("&", "&&");
            trayStart.Text = "Включить наблюдение" + suffix;
            trayStop.Text = "Выключить наблюдение" + suffix;
            trayExit.Enabled = !busy;
            ApplyShieldState(!watching ? idleTrayIcon : item.Link == LinkState.Up ? connectedTrayIcon : waitingTrayIcon);
            detail.Text = item == null ? message : item.ToString() + " · " + item.Message;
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
            trayClock.Stop();
            foreach (var item in sessions) StopWatch(item, "");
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
