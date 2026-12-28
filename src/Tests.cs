using System;
using System.IO;
using System.Linq;

namespace VpnWatch
{
    internal static class Tests
    {
        private static int Main(string[] args)
        {
            try
            {
                TestSchedule();
                Console.WriteLine("PASS: explicit start/stop, 2s polling during a long dial, retry ceiling, auth failure classification.");
                TestWatchData();
                Console.WriteLine("PASS: profile identity, auto-monitor preference, bounded persistent history, startup command.");
                if (args.Contains("--probe"))
                {
                    Console.OutputEncoding = System.Text.Encoding.UTF8;
                    var profiles = Ras.Profiles();
                    Console.WriteLine("RAS enumeration: {0} VPN profiles", profiles.Count);
                    foreach (VpnProfile profile in profiles)
                    {
                        Console.WriteLine("{0}: state={1}", profile, Ras.State(profile));
                        Console.WriteLine("WindowsSavedPassword={0}", Ras.HasSavedPassword(profile));
                    }
                }
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }

        private static void TestSchedule()
        {
            var schedule = new RetrySchedule();
            Assert(!schedule.ShouldDial(LinkState.Down, false, 0), "No auto-start on application launch.");
            schedule.Start(0);
            Assert(schedule.ShouldDial(LinkState.Down, false, 0), "Arming a disconnected profile allows dial.");
            Assert(!schedule.ShouldDial(LinkState.Up, false, 2000), "An established tunnel is preserved.");
            for (long time = 2000; time < 120000; time += 2000)
            {
                Assert(!schedule.ShouldDial(LinkState.Connecting, false, time), "Wait for an external connection attempt.");
                Assert(!schedule.ShouldDial(LinkState.Down, true, time), "Do not start a second attempt while the first is pending.");
            }
            schedule.Failed(120000, 5, 60);
            Assert(!schedule.ShouldDial(LinkState.Down, false, 124000), "Wait for the configured retry delay.");
            Assert(schedule.ShouldDial(LinkState.Down, false, 126000), "Dial at the first poll after the delay.");
            schedule.Failed(130000, 5, 60);
            Assert(schedule.Due == 140000, "Retry delay increases after consecutive errors.");
            for (int i = 0; i < 10; i++) schedule.Failed(150000, 5, 17);
            Assert(schedule.Due == 167000, "Cap backoff at the configured maximum.");
            schedule.Reset(180000);
            schedule.Failed(180000, 3, 17);
            Assert(schedule.Due == 183000, "Recovering a connection resets the delay and uses current settings.");
            Assert(!schedule.ShouldDial(LinkState.Disconnecting, false, 185000), "Wait for Windows to release the previous tunnel.");
            schedule.Stop();
            Assert(!schedule.ShouldDial(LinkState.Down, false, 200000), "No retries after stop, even after deadline.");
            Assert(RetrySchedule.MustPause(691) && RetrySchedule.MustPause(RasFailure.NoSavedPassword)
                && RetrySchedule.MustPause(0x800B010F) && !RetrySchedule.MustPause(628), "Authentication and certificate errors must not be retried blindly.");
        }

        private static void TestWatchData()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "VpnWatch.Tests." + Guid.NewGuid().ToString("N"));
            try
            {
                var first = new WatchData(path);
                Assert(!first.StartMonitoring && !first.HasProfile, "Fresh settings must leave auto-monitoring off.");
                var id = Guid.NewGuid();
                first.StartMonitoring = true;
                first.SavePreferences(new VpnProfile("Рабочий VPN", @"C:\Test\vpn.pbk", id, false));
                var loaded = new WatchData(path);
                Assert(loaded.StartMonitoring && loaded.Matches(new VpnProfile("Переименованный VPN", null, id, false)),
                    "Restore a profile by identity after restart or rename.");
                Assert(!loaded.Matches(new VpnProfile("Рабочий VPN", @"C:\Test\vpn.pbk", Guid.NewGuid(), false)),
                    "A new profile with the same name is not the original profile.");
                loaded.StartMonitoring = false;
                loaded.SavePreferences(null);
                Assert(new WatchData(path).Matches(new VpnProfile("Рабочий VPN", null, id, false)),
                    "Turning off auto-monitoring without a selected profile must retain the saved identity.");
                loaded.SavePreferences(new VpnProfile("Test", @"C:\Test\vpn.pbk", Guid.Empty, true));
                loaded = new WatchData(path);
                Assert(!loaded.StartMonitoring && loaded.Matches(new VpnProfile("test", @"c:\test\vpn.pbk", Guid.Empty, true))
                    && !loaded.Matches(new VpnProfile("Test", @"C:\Test\vpn.pbk", Guid.Empty, false)),
                    "Profiles without an ID must match the Windows name, phone book, and scope.");
                var office = new VpnProfile("Офис", null, Guid.NewGuid(), false);
                var branch = new VpnProfile("Филиал", null, Guid.NewGuid(), true);
                loaded.SavePreferences(office, new[] { WatchData.Key(office), WatchData.Key(branch) });
                loaded = new WatchData(path);
                loaded.SavePreferences(branch);
                var group = new WatchData(path);
                Assert(group.HasTargetList && group.Targets.Count == 2 && group.Targets.Contains(WatchData.Key(office))
                    && group.Targets.Contains(WatchData.Key(branch)), "Focus changes preserve both watched VPNs.");
                group.SavePreferences(branch, new string[0]);
                group = new WatchData(path);
                Assert(group.HasTargetList && group.Targets.Count == 0, "Empty watch set must not resume the focused VPN.");
                loaded.SaveHistory(Enumerable.Range(0, 125).Select(n => "Событие " + n));
                var history = new WatchData(path).ReadHistory();
                Assert(history.Length == 100 && history[0] == "Событие 0" && history[99] == "Событие 99",
                    "Keep the newest 100 entries across launches.");
                Assert(WindowsStartup.Command(@"C:\VPN Tools\watch.exe") == "\"C:\\VPN Tools\\watch.exe\" --tray",
                    "The Windows startup command must quote the portable executable and request tray mode.");
            }
            finally
            {
                File.Delete(Path.Combine(path, "preferences.txt"));
                File.Delete(Path.Combine(path, "history.txt"));
                if (Directory.Exists(path)) Directory.Delete(path);
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
