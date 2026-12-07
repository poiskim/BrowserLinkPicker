using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed class Browser
{
    internal string Name;
    internal string Executable;
    internal string PrivateFlag;
    internal string PrivateLabel;
    internal string ChromeData;
}

internal sealed class Choice
{
    internal Browser Browser;
    internal string Label;
    internal string Argument;
    internal bool IsPrivate;

    public override string ToString() { return Label; }
}

internal static class LinkPicker
{
    private const string Name = "Browser Link Picker";
    private const string BrowserId = "LocalBrowserLinkPicker";
    private const string ProtocolId = "LocalBrowserLinkPicker.URL";
    private const string Clients = @"Software\Clients\StartMenuInternet";
    private const string Client = Clients + @"\" + BrowserId;
    private const string Settings = @"Software\LocalBrowserLinkPicker";
    private const string CustomBrowsers = Settings + @"\Browsers";
    private static readonly string ApplicationPath = Application.ExecutablePath;
    private static readonly string Programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string ProgramsX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    private static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\";
    private static readonly HashSet<string> CommandHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "mshta.exe", "rundll32.exe", "wscript.exe",
        "cscript.exe", "explorer.exe", "iexplore.exe"
    };

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(uint flags, uint kind, string protocol, string extra,
        StringBuilder output, ref uint length);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);

    [STAThread]
    private static void Main(string[] args)
    {
        // Read the modifier before loading settings or inspecting any browsers.
        bool choose = args.Length == 1 && GetAsyncKeyState(0x11) < 0 && GetAsyncKeyState(0x10) < 0;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        try
        {
            if (args.Length == 0)
            {
                ShowSettings();
                return;
            }

            string url;
            if (args.Length != 1 || !TryWebAddress(args[0], out url))
            {
                Error("HTTP 또는 HTTPS 웹 링크만 열 수 있습니다.");
                return;
            }

            Choice choice = choose ? Pick(Discover()) : ReadDefault();
            if (!choose && (choice == null || !File.Exists(choice.Browser.Executable)))
            {
                Error("일반 클릭에 사용할 브라우저를 찾을 수 없습니다. Browser Link Picker를 열어 다시 선택해 주세요.");
                return;
            }

            if (choice != null)
                Open(choice, url);
        }
        catch (Exception ex)
        {
            if (!ExpectedFailure(ex)) throw;
            // An exception may contain the URL or profile path. Keep the message generic.
            Error("작업을 완료하지 못했습니다. 브라우저 설치와 Windows 기본 앱 설정을 확인해 주세요.");
        }
    }

    internal static bool TryWebAddress(string input, out string url)
    {
        url = null;
        Uri uri;
        if (string.IsNullOrEmpty(input) || input.Any(c => char.IsControl(c) || c == '"') ||
            !(input.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
              input.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) ||
            !Uri.TryCreate(input, UriKind.Absolute, out uri) || string.IsNullOrEmpty(uri.Host))
            return false;

        url = input;
        return true;
    }

    // Escape one argument for the Windows argv quoting rules. No shell interprets this string.
    internal static string Quote(string value)
    {
        var result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }

            result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
            result.Append(c);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    internal static string[] ParseCommand(string command)
    {
        int count;
        IntPtr pointer = CommandLineToArgvW(command, out count);
        if (pointer == IntPtr.Zero)
            return new string[0];
        try
        {
            var result = new string[count];
            for (int i = 0; i < count; i++)
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, i * IntPtr.Size));
            return result;
        }
        finally { LocalFree(pointer); }
    }

    private static string ExecutableFromCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        string expanded = Environment.ExpandEnvironmentVariables(command.Trim());
        string[] args = ParseCommand(expanded);
        if (args.Length > 0 && IsBrowserPath(args[0]))
            return args[0];

        // Some installers register an unquoted executable path containing spaces.
        int extension = expanded.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (extension > 0)
        {
            string executable = expanded.Substring(0, extension + 4);
            if (IsBrowserPath(executable))
                return executable;
        }

        return null;
    }

    private static bool IsBrowserPath(string path)
    {
        return !string.IsNullOrWhiteSpace(path) && path.Length > 3 && path[1] == ':' &&
            (path[2] == '\\' || path[2] == '/') &&
            path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path) &&
            !string.Equals(path, ApplicationPath, StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith(Windows, StringComparison.OrdinalIgnoreCase) &&
            !CommandHosts.Contains(Path.GetFileName(path));
    }

    internal static bool IsChromiumBrowser(string executable)
    {
        return new[] { "chrome.exe", "msedge.exe", "brave.exe", "vivaldi.exe", "chromium.exe",
            "thorium.exe" }.Contains(Path.GetFileName(executable).ToLowerInvariant());
    }

    private static Browser MakeBrowser(string name, string executable)
    {
        var browser = new Browser { Name = name, Executable = executable };
        string file = Path.GetFileName(executable).ToLowerInvariant();

        if (file == "msedge.exe")
        {
            browser.PrivateFlag = "--inprivate";
            browser.PrivateLabel = "InPrivate";
        }
        else if (file == "opera.exe" ||
            (file == "launcher.exe" && (name.IndexOf("Opera", StringComparison.OrdinalIgnoreCase) >= 0 ||
                executable.IndexOf(@"\Opera", StringComparison.OrdinalIgnoreCase) >= 0)))
        {
            browser.PrivateFlag = "--private";
            browser.PrivateLabel = "시크릿";
        }
        else if (new[] { "firefox.exe", "librewolf.exe", "waterfox.exe", "floorp.exe", "zen.exe" }.Contains(file))
        {
            browser.PrivateFlag = "-private-window";
            browser.PrivateLabel = "사생활 보호";
        }
        else if (IsChromiumBrowser(executable))
        {
            browser.PrivateFlag = "--incognito";
            browser.PrivateLabel = "시크릿";
            if (file == "chrome.exe" && executable.IndexOf(@"\Google\", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string channel = new[] { "Chrome SxS", "Chrome Beta", "Chrome Dev", "Chrome" }
                    .FirstOrDefault(c => executable.IndexOf(@"\Google\" + c + @"\", StringComparison.OrdinalIgnoreCase) >= 0);
                if (channel != null)
                    browser.ChromeData = Path.Combine(Local, "Google", channel, "User Data");
            }
        }

        return browser;
    }

    private static string RegistryText(RegistryKey root, string path, string name)
    {
        using (var key = root.OpenSubKey(path))
            return key == null ? null : key.GetValue(name) as string;
    }

    private static void AddBrowser(Dictionary<string, Browser> browsers, string name, string path,
        bool requireSeparateName = false)
    {
        if (!IsBrowserPath(path) || browsers.ContainsKey(path))
            return;
        if (requireSeparateName && browsers.Values.Any(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)))
            return;

        if (string.IsNullOrWhiteSpace(name) || name.StartsWith("@", StringComparison.Ordinal))
        {
            var version = FileVersionInfo.GetVersionInfo(path);
            name = string.IsNullOrWhiteSpace(version.ProductName) ? Path.GetFileNameWithoutExtension(path) : version.ProductName;
        }

        browsers.Add(path, MakeBrowser(name, path));
    }

    private static void AddRegistryBrowsers(Dictionary<string, Browser> browsers, RegistryKey root)
    {
        using (var clients = root.OpenSubKey(Clients))
        {
            if (clients != null)
            {
                foreach (string id in clients.GetSubKeyNames())
                {
                    if (id == BrowserId)
                        continue;

                    string path = Clients + @"\" + id;
                    AddBrowser(browsers, RegistryText(root, path, null) ?? id,
                        ExecutableFromCommand(RegistryText(root, path + @"\shell\open\command", null)));
                }
            }
        }

        using (var registered = root.OpenSubKey(@"Software\RegisteredApplications"))
        {
            if (registered == null)
                return;
            foreach (string id in registered.GetValueNames())
            {
                if (id == BrowserId)
                    continue;
                var capability = registered.GetValue(id) as string;
                if (string.IsNullOrEmpty(capability))
                    continue;

                string schemePath = capability + @"\URLAssociations";
                string progId = RegistryText(root, schemePath, "https") ?? RegistryText(root, schemePath, "http");
                if (string.IsNullOrWhiteSpace(progId) || progId == ProtocolId)
                    continue;

                string commandKey = progId + @"\shell\open\command";
                string command = RegistryText(root, @"Software\Classes\" + commandKey, null)
                    ?? RegistryText(Registry.ClassesRoot, commandKey, null);
                AddBrowser(browsers, RegistryText(root, capability, "ApplicationName") ?? id,
                    ExecutableFromCommand(command), true);
            }
        }
    }

    internal static List<Browser> Discover()
    {
        var browsers = new Dictionary<string, Browser>(StringComparer.OrdinalIgnoreCase);
        var views = Environment.Is64BitOperatingSystem
            ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
            : new[] { RegistryView.Default };
        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (RegistryView view in views)
            {
                try
                {
                    using (var root = RegistryKey.OpenBaseKey(hive, view))
                        AddRegistryBrowsers(browsers, root);
                }
                catch (UnauthorizedAccessException) { }
                catch (SecurityException) { }
            }
        }

        foreach (string directory in new[] { Programs, ProgramsX86, Local, Path.Combine(Local, "Programs") }
            .Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AddBrowser(browsers, "Microsoft Edge", Path.Combine(directory, @"Microsoft\Edge\Application\msedge.exe"), true);
            AddBrowser(browsers, "Google Chrome", Path.Combine(directory, @"Google\Chrome\Application\chrome.exe"), true);
            AddBrowser(browsers, "Mozilla Firefox", Path.Combine(directory, @"Mozilla Firefox\firefox.exe"), true);
            AddBrowser(browsers, "Brave", Path.Combine(directory, @"BraveSoftware\Brave-Browser\Application\brave.exe"), true);
            AddBrowser(browsers, "Vivaldi", Path.Combine(directory, @"Vivaldi\Application\vivaldi.exe"), true);
            AddBrowser(browsers, "Opera", Path.Combine(directory, @"Opera\opera.exe"), true);
            AddBrowser(browsers, "Opera", Path.Combine(directory, @"Opera\launcher.exe"), true);
            AddBrowser(browsers, "Opera GX", Path.Combine(directory, @"Opera GX\opera.exe"), true);
            AddBrowser(browsers, "Opera GX", Path.Combine(directory, @"Opera GX\launcher.exe"), true);
        }

        using (var custom = Registry.CurrentUser.OpenSubKey(CustomBrowsers))
        {
            if (custom != null)
                foreach (string executable in custom.GetValueNames())
                    AddBrowser(browsers, null, executable);
        }

        string current = PreviousWindowsBrowser();
        AddBrowser(browsers, null, current);
        var saved = ReadDefault();
        if (saved != null)
            AddBrowser(browsers, saved.Browser.Name, saved.Browser.Executable);

        return browsers.Values.OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(b => b.Executable, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static List<KeyValuePair<string, string>> ReadProfiles(string dataDirectory)
    {
        var profiles = new List<KeyValuePair<string, string>>();
        if (dataDirectory == null)
            return profiles;

        try
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            var state = serializer.DeserializeObject(File.ReadAllText(Path.Combine(dataDirectory, "Local State")))
                as Dictionary<string, object>;
            var cache = JsonMap(JsonMap(state, "profile"), "info_cache");
            if (cache == null)
                return profiles;

            foreach (var item in cache)
            {
                string directory = item.Key;
                if (string.IsNullOrWhiteSpace(directory) || directory == "." || directory == ".." ||
                    directory.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    directory == "Guest Profile" || directory == "System Profile" ||
                    !Directory.Exists(Path.Combine(dataDirectory, directory)))
                    continue;

                var fields = item.Value as Dictionary<string, object>;
                object value;
                if (fields == null || (fields.TryGetValue("is_omitted_from_profile_list", out value) && Equals(value, true)))
                    continue;
                string profileName = fields.TryGetValue("name", out value) ? value as string : null;
                profiles.Add(new KeyValuePair<string, string>(directory,
                    string.IsNullOrWhiteSpace(profileName) ? directory : profileName));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        return profiles.OrderBy(p => p.Value, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static Dictionary<string, object> JsonMap(Dictionary<string, object> input, string key)
    {
        object value;
        return input != null && input.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
    }

    internal static List<Choice> MakeChoices(IEnumerable<Browser> browsers, bool includePrivate, bool includeBrowserDefault)
    {
        var choices = new List<Choice>();
        foreach (var browser in browsers)
        {
            var profiles = ReadProfiles(browser.ChromeData);
            if (profiles.Count == 0 || includeBrowserDefault)
            {
                choices.Add(new Choice { Browser = browser, Label = browser.Name +
                    (profiles.Count == 0 ? "" : " · 기본 프로필") });
            }

            foreach (var profile in profiles)
            {
                bool duplicate = profiles.Count(p => StringComparer.CurrentCultureIgnoreCase.Equals(p.Value, profile.Value)) > 1;
                string label = browser.Name + " · " + profile.Value + (duplicate ? " (" + profile.Key + ")" : "");
                choices.Add(new Choice { Browser = browser, Label = label, Argument = "--profile-directory=" + profile.Key });
            }

            if (includePrivate && browser.PrivateFlag != null)
                choices.Add(new Choice { Browser = browser, Label = browser.Name + " · " + browser.PrivateLabel,
                    Argument = browser.PrivateFlag, IsPrivate = true });
        }
        return choices;
    }

    private static string QueryAssociation(string scheme, uint kind)
    {
        // ASSOCF_IS_PROTOCOL. Query through Windows without changing UserChoice.
        const uint protocolFlag = 0x1000;
        uint size = 0;
        AssocQueryString(protocolFlag, kind, scheme, null, null, ref size);
        if (size == 0 || size > 32768)
            return null;

        var result = new StringBuilder((int)size);
        return AssocQueryString(protocolFlag, kind, scheme, null, result, ref size) == 0 ? result.ToString() : null;
    }

    private static string PreviousWindowsBrowser()
    {
        foreach (string scheme in new[] { "https", "http" })
        {
            string executable = QueryAssociation(scheme, 2);
            if (IsBrowserPath(executable))
                return executable;

            try
            {
                string progId = ReadUserChoice(scheme);
                if (!string.IsNullOrEmpty(progId))
                {
                    string command = RegistryText(Registry.ClassesRoot, progId + @"\shell\open\command", null);
                    executable = ExecutableFromCommand(command);
                    if (IsBrowserPath(executable))
                        return executable;
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (SecurityException) { }
        }
        return null;
    }

    private static string ReadUserChoice(string scheme)
    {
        return RegistryText(Registry.CurrentUser,
            @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\" + scheme + @"\UserChoice", "ProgId");
    }

    private static bool IsWindowsHandler()
    {
        // ASSOCSTR_PROGID uses the effective association selected by the user.
        return string.Equals(QueryAssociation("http", 20), ProtocolId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(QueryAssociation("https", 20), ProtocolId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ReadUserChoice("http"), ProtocolId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ReadUserChoice("https"), ProtocolId, StringComparison.OrdinalIgnoreCase);
    }

    private static Choice ReadDefault()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(Settings))
        {
            if (key == null)
                return null;
            var value = key.GetValue("DefaultBrowser") as string[];
            if (value == null || value.Length < 2 || value.Length > 3 || !IsBrowserPath(value[0]))
                return null;

            return new Choice
            {
                Browser = new Browser { Executable = value[0], Name = value[1] },
                Argument = value.Length == 3 && value[2].StartsWith("--profile-directory=", StringComparison.Ordinal) &&
                    Path.GetFileName(value[0]).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) ? value[2] : null
            };
        }
    }

    private static void SaveDefault(Choice choice)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(Settings))
            key.SetValue("DefaultBrowser", string.IsNullOrEmpty(choice.Argument)
                ? new[] { choice.Browser.Executable, choice.Browser.Name }
                : new[] { choice.Browser.Executable, choice.Browser.Name, choice.Argument }, RegistryValueKind.MultiString);
    }

    private static void Register()
    {
        string classes = @"Software\Classes\" + ProtocolId;
        SetRegistry(classes, null, Name);
        SetRegistry(classes, "URL Protocol", "");
        SetRegistry(classes + @"\DefaultIcon", null, Quote(ApplicationPath) + ",0");
        SetRegistry(classes + @"\shell\open\command", null, Quote(ApplicationPath) + " \"%1\"");
        SetRegistry(Client, null, Name);
        SetRegistry(Client + @"\DefaultIcon", null, Quote(ApplicationPath) + ",0");
        SetRegistry(Client + @"\shell\open\command", null, Quote(ApplicationPath));

        string capabilities = Client + @"\Capabilities";
        SetRegistry(capabilities, "ApplicationName", Name);
        SetRegistry(capabilities, "ApplicationDescription", "Choose which browser opens a web link.");
        SetRegistry(capabilities + @"\URLAssociations", "http", ProtocolId);
        SetRegistry(capabilities + @"\URLAssociations", "https", ProtocolId);
        SetRegistry(@"Software\RegisteredApplications", BrowserId, capabilities);
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
    }

    private static void SetRegistry(string path, string name, string value)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(path))
            key.SetValue(name ?? "", value);
    }

    private static void Unregister()
    {
        if (IsWindowsHandler())
        {
            Error("먼저 Windows 기본 앱에서 다른 브라우저를 HTTP와 HTTPS에 지정해 주세요.");
            WindowsSettings(false);
            return;
        }

        using (var registered = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", true))
        {
            if (registered != null)
                registered.DeleteValue(BrowserId, false);
        }
        Registry.CurrentUser.DeleteSubKeyTree(Client, false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\" + ProtocolId, false);
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        MessageBox.Show("Windows 링크 처리기 등록을 해제했습니다.", Name);
    }

    private static void WindowsSettings(bool specific)
    {
        Process.Start(new ProcessStartInfo(specific ? "ms-settings:defaultapps?registeredAppUser=" +
            Uri.EscapeDataString(BrowserId) : "ms-settings:defaultapps") { UseShellExecute = true });
    }

    private static bool PrivateModeDisabled(Choice choice)
    {
        if (!choice.IsPrivate)
            return false;

        string file = Path.GetFileName(choice.Browser.Executable).ToLowerInvariant();
        string policy;
        string setting;
        if (file == "msedge.exe")
        {
            policy = @"Software\Policies\Microsoft\Edge";
            setting = "InPrivateModeAvailability";
        }
        else if (file == "chrome.exe" && choice.Browser.ChromeData != null)
        {
            policy = @"Software\Policies\Google\Chrome";
            setting = "IncognitoModeAvailability";
        }
        else if (file == "firefox.exe")
        {
            policy = @"Software\Policies\Mozilla\Firefox";
            setting = "DisablePrivateBrowsing";
        }
        else
            return false;

        foreach (RegistryKey hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using (var key = hive.OpenSubKey(policy))
            {
                if (key != null && Equals(key.GetValue(setting), 1))
                    return true;
            }
        }
        return false;
    }

    internal static string BrowserArguments(Choice choice, string url)
    {
        string argument = string.IsNullOrEmpty(choice.Argument) ? "" : Quote(choice.Argument) + " ";
        // Chromium supports -- to end switch parsing. Firefox's private switch expects the URL next.
        if (IsChromiumBrowser(choice.Browser.Executable))
            argument += "-- ";
        return argument + Quote(url);
    }

    private static void Open(Choice choice, string url)
    {
        if (PrivateModeDisabled(choice))
        {
            Error("이 브라우저는 정책으로 비공개 창이 꺼져 있습니다. 링크를 열지 않았습니다.");
            return;
        }

        using (var process = Process.Start(new ProcessStartInfo(choice.Browser.Executable,
            BrowserArguments(choice, url))
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(choice.Browser.Executable)
        }))
        {
            // The browser owns the new window. No need to wait for it.
        }
    }

    private static Choice Pick(List<Browser> browsers)
    {
        var choices = MakeChoices(browsers, true, false);
        if (choices.Count == 0)
        {
            Error("이 PC에서 실행할 수 있는 브라우저를 찾지 못했습니다.");
            return null;
        }

        using (var form = MakeForm("브라우저 선택", 500, Math.Min(446, 116 + choices.Count * 23)))
        {
            form.TopMost = true;
            AddLabel(form, "이 링크를 열 브라우저를 선택하세요.", 16);
            int bottom = form.ClientSize.Height - 48;
            var list = new ListBox { Left = 16, Top = 49, Width = form.ClientSize.Width - 32,
                Height = bottom - 57, IntegralHeight = false, AccessibleName = "브라우저 목록" };
            list.Items.AddRange(choices.Cast<object>().ToArray());
            form.Controls.Add(list);

            var open = MakeButton(form, "열기", 300, bottom, 84);
            var cancel = MakeButton(form, "취소", 394, bottom, 88);
            open.DialogResult = DialogResult.OK;
            open.Enabled = false;
            cancel.DialogResult = DialogResult.Cancel;
            form.AcceptButton = open;
            form.CancelButton = cancel;
            form.ActiveControl = list;
            list.SelectedIndexChanged += delegate { open.Enabled = list.SelectedIndex >= 0; };
            list.DoubleClick += delegate { if (open.Enabled) open.PerformClick(); };
            form.Shown += delegate { form.Activate(); };
            return form.ShowDialog() == DialogResult.OK ? list.SelectedItem as Choice : null;
        }
    }

    private static void ShowSettings()
    {
        var choices = MakeChoices(Discover(), false, true);
        var saved = ReadDefault();
        string previous = PreviousWindowsBrowser();

        using (var form = MakeForm(Name, 550, 241))
        {
            AddLabel(form, "일반 클릭에 사용할 브라우저", 16);
            var list = new ComboBox { Left = 16, Top = 43, Width = 514,
                DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "일반 클릭에 사용할 브라우저" };
            list.Items.AddRange(choices.Cast<object>().ToArray());
            form.Controls.Add(list);

            string path = saved != null ? saved.Browser.Executable : previous;
            string arg = saved != null ? saved.Argument : null;
            int current = choices.FindIndex(c => string.Equals(c.Browser.Executable, path, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Argument, arg, StringComparison.Ordinal));
            list.SelectedIndex = current;

            var detail = new Label { Left = 16, Top = 80, Width = 515, Height = 61,
                Text = "Ctrl + Shift를 누른 채 외부 앱의 웹 링크를 클릭하면 선택창이 열립니다.\r\n" +
                    "처음에는 등록한 뒤 Windows에서 HTTP와 HTTPS의 기본 앱을 지정하세요." };
            form.Controls.Add(detail);

            var save = MakeButton(form, "저장", 16, 145, 90);
            var register = MakeButton(form, "등록 및 기본 앱 열기", 116, 145, 190);
            var unregister = MakeButton(form, "등록 해제", 316, 145, 100);
            var add = MakeButton(form, "목록에 추가", 426, 145, 104);
            var notice = new Label { Left = 16, Top = 189, Width = 515, Height = 40 };
            form.Controls.Add(notice);
            Action update = delegate
            {
                save.Enabled = list.SelectedItem is Choice;
                register.Enabled = save.Enabled;
                notice.Text = list.SelectedIndex < 0 ? "일반 클릭에 사용할 브라우저를 목록에서 선택하세요." : "";
            };
            update();
            list.SelectedIndexChanged += delegate { update(); };
            save.Click += delegate
            {
                TrySetting(delegate
                {
                    SaveDefault((Choice)list.SelectedItem);
                    notice.Text = "일반 클릭에 사용할 브라우저를 저장했습니다.";
                });
            };
            register.Click += delegate
            {
                TrySetting(delegate
                {
                    SaveDefault((Choice)list.SelectedItem);
                    Register();
                    notice.Text = "Windows에 등록했습니다. 기본 앱 설정을 완료해 주세요.";
                    WindowsSettings(true);
                });
            };
            unregister.Click += delegate { TrySetting(Unregister); };
            add.Click += delegate
            {
                TrySetting(delegate
                {
                    using (var dialog = new OpenFileDialog { Title = "브라우저 실행 파일 선택",
                        Filter = "Windows 실행 파일 (*.exe)|*.exe", CheckFileExists = true, DereferenceLinks = true })
                    {
                        if (dialog.ShowDialog(form) != DialogResult.OK)
                            return;
                        if (!IsBrowserPath(dialog.FileName))
                        {
                            Error("브라우저의 실행 파일을 선택해 주세요.");
                            return;
                        }
                        string executable = dialog.FileName;
                        SetRegistry(CustomBrowsers, executable, "");
                        var refreshed = MakeChoices(Discover(), false, true);
                        list.Items.Clear();
                        list.Items.AddRange(refreshed.Cast<object>().ToArray());
                        list.SelectedIndex = refreshed.FindIndex(c => string.Equals(c.Browser.Executable, executable,
                            StringComparison.OrdinalIgnoreCase));
                    }
                });
            };
            form.ShowDialog();
        }
    }

    private static void TrySetting(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            if (!ExpectedFailure(ex)) throw;
            Error("설정을 변경하지 못했습니다. Windows 계정의 기본 앱 변경 권한을 확인해 주세요.");
        }
    }

    private static Form MakeForm(string title, int width, int height)
    {
        return new Form { Text = title, ClientSize = new Size(width, height), AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen, Font = SystemFonts.MessageBoxFont };
    }

    private static void AddLabel(Form form, string text, int top)
    {
        form.Controls.Add(new Label { Left = 16, Top = top, AutoSize = true, Text = text });
    }

    private static Button MakeButton(Form form, string text, int x, int y, int width)
    {
        var button = new Button { Left = x, Top = y, Width = width, Height = 33, Text = text };
        form.Controls.Add(button);
        return button;
    }

    private static bool ExpectedFailure(Exception ex)
    {
        return ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception ||
            ex is SecurityException || ex is ArgumentException || ex is InvalidOperationException;
    }

    private static void Error(string message)
    {
        MessageBox.Show(message, Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
