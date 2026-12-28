using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace VpnWatch
{
    internal sealed class WatchData
    {
        public static readonly string DefaultDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VpnWatch");
        public const int HistoryLimit = 100;
        private readonly string directory;
        private Guid profileId;
        private string profileName = "", profileBook = "";
        private bool profileAllUsers;

        public bool StartMonitoring;
        public readonly HashSet<string> Targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public bool HasTargetList { get; private set; }

        public static string Key(VpnProfile profile)
        {
            string identity = profile.Id != Guid.Empty ? profile.Id.ToString() :
                profile.Name + "\0" + (profile.Book ?? "");
            return (profile.AllUsers ? "shared:" : "user:") + identity;
        }
        public bool HasProfile { get { return profileName.Length != 0; } }

        public WatchData(string directory)
        {
            this.directory = directory;
            string[] lines = Read("preferences.txt", 1048576);
            if (lines.Length < 5 || (lines.Length > 5 && lines[5] != "targets-v1")) return;
            bool auto, allUsers;
            Guid id;
            if (!Boolean.TryParse(lines[0], out auto) || !Guid.TryParse(lines[1], out id) ||
                !Boolean.TryParse(lines[2], out allUsers)) return;
            try
            {
                string name = Decode(lines[3]), book = Decode(lines[4]);
                if (lines.Length > 5)
                {
                    Targets.UnionWith(lines.Skip(6).Select(Decode).ToArray());
                    HasTargetList = true;
                }
                StartMonitoring = auto;
                profileId = id;
                profileAllUsers = allUsers;
                profileName = name;
                profileBook = book;
            }
            catch (FormatException) { }
        }

        private static string Decode(string value)
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }

        private static string Encode(string value)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        }

        public bool Matches(VpnProfile profile)
        {
            if (!HasProfile || profile == null || profileAllUsers != profile.AllUsers) return false;
            if (profileId != Guid.Empty) return profile.Id == profileId;
            return String.Equals(profileName, profile.Name, StringComparison.OrdinalIgnoreCase) &&
                   String.Equals(profileBook, profile.Book ?? "", StringComparison.OrdinalIgnoreCase);
        }

        public void SavePreferences(VpnProfile profile, IEnumerable<string> targets = null)
        {
            var id = profile == null ? profileId : profile.Id;
            var name = profile == null ? profileName : profile.Name;
            var book = profile == null ? profileBook : profile.Book ?? "";
            var allUsers = profile == null ? profileAllUsers : profile.AllUsers;
            var lines = new List<string> { StartMonitoring.ToString(), id.ToString(), allUsers.ToString(), Encode(name), Encode(book) };
            var saved = targets == null ? Targets.ToArray() : targets.ToArray();
            if (targets != null || HasTargetList)
            {
                lines.Add("targets-v1");
                lines.AddRange(saved.Select(Encode));
            }
            Write("preferences.txt", lines);
            if (targets != null)
            {
                Targets.Clear();
                Targets.UnionWith(saved);
                HasTargetList = true;
            }
            profileId = id;
            profileName = name;
            profileBook = book;
            profileAllUsers = allUsers;
        }

        public string[] ReadHistory() { return Read("history.txt", 262144).Take(HistoryLimit).ToArray(); }
        public void SaveHistory(IEnumerable<string> entries) { Write("history.txt", entries.Take(HistoryLimit)); }

        private string[] Read(string name, int limit)
        {
            try
            {
                string file = Path.Combine(directory, name);
                if (File.Exists(file) && new FileInfo(file).Length <= limit) return File.ReadAllLines(file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return new string[0];
        }

        private void Write(string name, IEnumerable<string> lines)
        {
            Directory.CreateDirectory(directory);
            string file = Path.Combine(directory, name);
            string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temporary, lines);
                if (File.Exists(file)) File.Replace(temporary, file, null);
                else File.Move(temporary, file);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    internal static class WindowsStartup
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string Name = "silik-vpn-watcher";

        public static bool IsEnabled()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && key.GetValue(Name) != null;
        }

        public static string Command(string executable)
        {
            return "\"" + executable + "\" --tray";
        }

        public static void SetEnabled(bool enabled, string executable)
        {
            string command = Command(executable);
            if (enabled && command.Length > 260)
                throw new IOException("Для автозапуска переместите программу в папку с более коротким путём.");
            using (RegistryKey key = enabled ? Registry.CurrentUser.CreateSubKey(RunKey) : Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (enabled) key.SetValue(Name, command, RegistryValueKind.String);
                else if (key != null) key.DeleteValue(Name, false);
            }
        }
    }
}
