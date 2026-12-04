using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Serialization;

public sealed class LaunchRule
{
    public string DisplayName { get; set; }
    public string ProgramPath { get; set; }
    public string Arguments { get; set; }
    public string StartIn { get; set; }
    public string AllowedIps { get; set; }
    public bool StartOnSignIn { get; set; }
    internal bool IsOpen { get; set; }

    internal string Name
    {
        get { return String.IsNullOrWhiteSpace(DisplayName) ? Path.GetFileName(ProgramPath) : DisplayName; }
    }

    internal IPAddress Start(Func<IPAddress> lookup)
    {
        if (!File.Exists(ProgramPath) ||
            !String.Equals(Path.GetExtension(ProgramPath), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Файл .exe отсутствует. Обновите правило.");

        var address = IpPolicy.Verify(AllowedIps, lookup);
        var start = new ProcessStartInfo(ProgramPath, Arguments ?? "")
        {
            UseShellExecute = false,
            WorkingDirectory = Directory.Exists(StartIn) ? StartIn : Path.GetDirectoryName(ProgramPath)
        };
        using (Process.Start(start)) { }
        return address;
    }

}

internal static class IpPolicy
{
    internal static IPAddress ParseAddress(string text)
    {
        IPAddress address;
        if (!IPAddress.TryParse(text, out address) || text.Contains("%"))
            throw new FormatException("Некорректный IP-адрес: " + text);

        if (address.AddressFamily == AddressFamily.InterNetwork &&
            !String.Equals(text, address.ToString(), StringComparison.Ordinal))
            throw new FormatException("Введите IPv4 как четыре числа через точку: " + text);

        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    internal static IPAddress[] ParseList(string text)
    {
        var addresses = text.Split(new[] { ' ', ',', ';', '\r', '\n', '\t' },
                                   StringSplitOptions.RemoveEmptyEntries)
                            .Select(ParseAddress).Distinct().ToArray();
        if (addresses.Length == 0)
            throw new FormatException("Укажите хотя бы один разрешённый IP-адрес.");
        return addresses;
    }

    internal static IPAddress ReadPublicAddress()
    {
        var request = (HttpWebRequest)WebRequest.Create("https://api64.ipify.org/");
        request.Proxy = null;
        request.AllowAutoRedirect = false;
        request.Timeout = 5000;
        request.ReadWriteTimeout = 5000;
        request.KeepAlive = false;

        using (var response = (HttpWebResponse)request.GetResponse())
        {
            if (response.StatusCode != HttpStatusCode.OK)
                throw new IOException("Сервис проверки IP вернул ошибку.");

            using (var reader = new StreamReader(response.GetResponseStream()))
            {
                var buffer = new char[65];
                int count = reader.ReadBlock(buffer, 0, buffer.Length);
                if (count == buffer.Length)
                    throw new FormatException("Неожиданный ответ сервиса проверки IP.");
                return ParseAddress(new String(buffer, 0, count).Trim());
            }
        }
    }

    internal static IPAddress Verify(string allowedIps, Func<IPAddress> lookup)
    {
        var allowed = ParseList(allowedIps);
        var current = lookup();
        if (!allowed.Contains(current))
            throw new InvalidOperationException("Запуск заблокирован. Текущий IP: " + current
                + Environment.NewLine + "Разрешены: " + String.Join(", ", allowed.Select(ip => ip.ToString())));
        return current;
    }
}

internal sealed class LauncherWindow : Form
{
    private static readonly string DefaultSettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IpLaunch", "rules.xml");
    private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(List<LaunchRule>));

    private readonly string settingsPath;
    private List<LaunchRule> rules = new List<LaunchRule>();
    private readonly ListView programs = LauncherStyle.List();
    private readonly AppIcons icons;
    private readonly Label empty = new Label();
    private readonly TextBox path = new TextBox();
    private readonly TextBox ips = new TextBox();
    private readonly Label status = new Label();
    private readonly CheckBox startLauncher = new CheckBox();
    private readonly CheckBox startProgram = new CheckBox();
    private readonly WindowsStartup windowsStartup;
    private readonly Button launch;
    private readonly Button delete;
    private LaunchRule selectedApp;
    private bool refreshing;
    private bool checking;

    internal LauncherWindow(string settingsPath = null, WindowsStartup windowsStartup = null)
    {
        this.settingsPath = settingsPath ?? DefaultSettingsPath;
        this.windowsStartup = windowsStartup ?? new WindowsStartup();
        Text = "IP-лаунчер";
        Icon = Program.AppIcon;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(910, 663);
        MinimumSize = new Size(760, 620);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 11);
        ForeColor = LauncherStyle.Ink;
        BackColor = LauncherStyle.Surface;

        var layout = LauncherStyle.Layout(24, 4);
        Controls.Add(layout);
        layout.Controls.Add(LauncherStyle.Buttons(
            LauncherStyle.Label("IP-лаунчер", 24, true),
            LauncherStyle.Label("v" + BuildInfo.Version, 11, false),
            LauncherStyle.Button("Проверить обновления", CheckUpdates)));
        layout.Controls.Add(LauncherStyle.Label("Запускайте приложения с разрешённых внешних IP-адресов.", 11, false));
        startLauncher.Text = "Открывать IP-лаунчер при входе в Windows";
        startLauncher.AutoSize = true;
        startLauncher.Margin = new Padding(0, 2, 0, 10);
        layout.Controls.Add(startLauncher);
        delete = LauncherStyle.Button("Удалить выбранное", DeleteRule);
        layout.Controls.Add(LauncherStyle.Buttons(
            LauncherStyle.Label("Сохранённые правила", 13, true),
            LauncherStyle.Button("+ Добавить правило", NewRule, true), delete));
        programs.Columns.Add("Программа", 290);
        programs.Columns.Add("Разрешённые IP-адреса", 360);
        programs.Columns.Add("Автозапуск", 100);
        icons = new AppIcons(programs);
        programs.Resize += delegate { ResizeColumns(); };
        programs.SelectedIndexChanged += delegate { if (!refreshing) ShowSelectedRule(); };
        var rulesArea = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
        empty.Text = "Правил пока нет. Нажмите «Добавить правило», чтобы выбрать программу.";
        empty.Dock = DockStyle.Fill;
        empty.TextAlign = ContentAlignment.MiddleCenter;
        rulesArea.Controls.Add(programs);
        rulesArea.Controls.Add(empty);
        layout.Controls.Add(rulesArea);

        layout.Controls.Add(LauncherStyle.Label("Программа", 11, true));
        var fileRow = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
        fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        path.Dock = DockStyle.Fill;
        path.ReadOnly = true;
        path.BackColor = Color.White;
        path.Margin = new Padding(0, 7, 8, 0);
        fileRow.Controls.Add(path);
        fileRow.Controls.Add(LauncherStyle.Button("Выбрать программу…", Browse));
        layout.Controls.Add(fileRow);

        layout.Controls.Add(LauncherStyle.Label("Разрешённые IP-адреса через запятую или пробел", 11, true));
        ips.Dock = DockStyle.Top;
        ips.Margin = new Padding(0, 2, 0, 10);
        layout.Controls.Add(ips);
        startProgram.Text = "Запускать эту программу при входе в Windows после проверки IP";
        startProgram.AutoSize = true;
        startProgram.Margin = new Padding(0, 0, 0, 8);
        layout.Controls.Add(startProgram);
        launch = LauncherStyle.Button("Проверить IP и запустить", Launch, true);
        layout.Controls.Add(LauncherStyle.Buttons(LauncherStyle.Button("Сохранить правило", SaveRule), launch));
        status.Dock = DockStyle.Top;
        status.AutoSize = true;
        status.Margin = new Padding(0, 8, 0, 0);
        status.Text = "Внешний IP проверяется через ipify перед запуском.";
        layout.Controls.Add(status);
        layout.SizeChanged += delegate { status.MaximumSize = new Size(Math.Max(1, layout.ClientSize.Width - layout.Padding.Horizontal), 0); };

        try
        {
            string registered = this.windowsStartup.Read();
            startLauncher.Checked = registered != null;
            if (registered != null && !String.Equals(registered, this.windowsStartup.Command, StringComparison.OrdinalIgnoreCase))
                status.Text = "Автозапуск Windows указывает на другой файл. Снимите и снова установите флажок автозапуска.";
            startLauncher.Click += ToggleLauncherStartup;
        }
        catch (Exception error)
        {
            startLauncher.Enabled = false;
            status.Text = "Настройка автозапуска Windows недоступна. " + error.Message;
        }

        try
        {
            if (File.Exists(this.settingsPath))
                using (var input = File.OpenRead(this.settingsPath))
                    rules = (List<LaunchRule>)Serializer.Deserialize(input);
            RefreshRules(rules.Count > 0 ? 0 : -1);
        }
        catch (Exception error)
        {
            layout.Enabled = false;
            Shown += delegate { ShowError("Не удалось прочитать настройки.", error); };
        }

        path.TextChanged += delegate { UpdateLaunchButton(); };
        ips.TextChanged += delegate { UpdateLaunchButton(); };
        startProgram.CheckedChanged += delegate { UpdateLaunchButton(); };
        UpdateLaunchButton();
    }

    private void ResizeColumns()
    {
        int width = Math.Max(200, programs.ClientSize.Width - SystemInformation.VerticalScrollBarWidth);
        programs.Columns[0].Width = width * 37 / 100;
        programs.Columns[2].Width = Math.Max(100, width * 17 / 100);
        programs.Columns[1].Width = Math.Max(65, width - programs.Columns[0].Width - programs.Columns[2].Width);
    }

    private int SelectedIndex { get { return programs.SelectedIndices.Count == 0 ? -1 : programs.SelectedIndices[0]; } }

    private void RefreshRules(int selectedIndex)
    {
        refreshing = true;
        programs.BeginUpdate();
        try
        {
            programs.Items.Clear();
            foreach (var rule in rules)
                programs.Items.Add(new ListViewItem(new[] { rule.Name, rule.AllowedIps, rule.StartOnSignIn ? "Включён" : "—" })
                    { ToolTipText = rule.ProgramPath, ImageIndex = icons.ForPath(rule.ProgramPath) });
            if (selectedIndex >= 0)
                programs.Items[selectedIndex].Selected = true;
            empty.Visible = rules.Count == 0;
            programs.Visible = rules.Count > 0;
        }
        finally { programs.EndUpdate(); }
        refreshing = false;
        ShowSelectedRule();
    }

    private void ShowSelectedRule()
    {
        int index = SelectedIndex;
        var rule = index < 0 ? null : rules[index];
        selectedApp = rule;
        delete.Enabled = rule != null;
        path.Text = rule == null ? "" : rule.Name;
        ips.Text = rule == null ? "" : rule.AllowedIps;
        startProgram.Enabled = rule != null;
        startProgram.Checked = rule != null && rule.StartOnSignIn;
        UpdateLaunchButton();
    }

    private void UpdateLaunchButton()
    {
        int index = SelectedIndex;
        var rule = index < 0 ? null : rules[index];
        launch.Enabled = rule != null && selectedApp == rule && ips.Text == rule.AllowedIps &&
                         startProgram.Checked == rule.StartOnSignIn;
    }

    private void NewRule(object sender, EventArgs args)
    {
        PickProgram(true);
    }

    private void Browse(object sender, EventArgs args)
    {
        PickProgram(false);
    }

    private void PickProgram(bool adding)
    {
        using (var picker = new AppPicker())
        {
            if (picker.ShowDialog(this) != DialogResult.OK)
                return;
            var app = picker.SelectedApp;
            int existing = rules.FindIndex(rule => String.Equals(rule.ProgramPath, app.ProgramPath, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                RefreshRules(existing);
                status.Text = "Для этой программы уже есть правило.";
                return;
            }
            if (adding)
            {
                programs.SelectedIndices.Clear();
                ShowSelectedRule();
            }
            selectedApp = app;
            path.Text = app.Name;
            startProgram.Enabled = true;
            UpdateLaunchButton();
            ips.Focus();
            status.Text = "Укажите разрешённые IP-адреса и сохраните правило.";
        }
    }

    private void WriteRules(List<LaunchRule> updated)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
        string temporary = settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Open(temporary, FileMode.CreateNew))
                Serializer.Serialize(output, updated);
            if (File.Exists(settingsPath))
                File.Replace(temporary, settingsPath, null);
            else
                File.Move(temporary, settingsPath);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private void SaveRule(object sender, EventArgs args)
    {
        try
        {
            if (selectedApp == null || !File.Exists(selectedApp.ProgramPath))
                throw new IOException("Выберите программу.");
            string allowed = String.Join(", ", IpPolicy.ParseList(ips.Text).Select(ip => ip.ToString()));
            int index = SelectedIndex;
            if (rules.Where((rule, position) => position != index)
                     .Any(rule => String.Equals(rule.ProgramPath, selectedApp.ProgramPath, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Для этого файла уже есть правило. Выберите его в списке.");

            var updated = new List<LaunchRule>(rules);
            var replacement = new LaunchRule
            {
                DisplayName = selectedApp.DisplayName,
                ProgramPath = selectedApp.ProgramPath,
                Arguments = selectedApp.Arguments,
                StartIn = selectedApp.StartIn,
                AllowedIps = allowed,
                StartOnSignIn = startProgram.Checked
            };
            if (index < 0)
            {
                index = updated.Count;
                updated.Add(replacement);
            }
            else
                updated[index] = replacement;
            WriteRules(updated);
            rules = updated;
            RefreshRules(index);
            status.Text = replacement.StartOnSignIn && !startLauncher.Checked
                ? "Правило сохранено. Включите автозапуск лаунчера, чтобы оно срабатывало при входе в Windows."
                : "Правило сохранено.";
        }
        catch (Exception error) { ShowError("Правило не сохранено.", error); }
    }

    private void DeleteRule(object sender, EventArgs args)
    {
        int index = SelectedIndex;
        if (index < 0)
            return;
        if (MessageBox.Show(this, "Удалить правило для «" + rules[index].Name + "»?", Text,
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        try
        {
            var updated = new List<LaunchRule>(rules);
            updated.RemoveAt(index);
            WriteRules(updated);
            rules = updated;
            RefreshRules(Math.Min(index, rules.Count - 1));
            status.Text = "Правило удалено.";
        }
        catch (Exception error) { ShowError("Правило не удалено.", error); }
    }

    private async void Launch(object sender, EventArgs args)
    {
        int index = SelectedIndex;
        if (index < 0 || !launch.Enabled)
            return;
        var rule = rules[index];
        var layout = Controls[0];
        checking = true;
        layout.Enabled = false;
        status.Text = "Проверяю внешний IP…";
        try
        {
            var address = await Task.Run(() => rule.Start(IpPolicy.ReadPublicAddress));
            if (IsDisposed || Disposing)
                return;
            status.Text = "Программа запущена. Проверенный IP: " + address;
        }
        catch (Exception error)
        {
            if (!IsDisposed && !Disposing)
                ShowError("Программа не запущена.", error);
        }
        finally
        {
            checking = false;
            if (!IsDisposed && !Disposing)
                layout.Enabled = true;
        }
    }

    private void ToggleLauncherStartup(object sender, EventArgs args)
    {
        try
        {
            windowsStartup.Set(startLauncher.Checked);
            status.Text = startLauncher.Checked
                ? "Лаунчер будет открываться при входе в Windows."
                : "Автозапуск лаунчера выключен.";
        }
        catch (Exception error)
        {
            startLauncher.Checked = !startLauncher.Checked;
            ShowError("Не удалось изменить автозапуск.", error);
        }
    }

    internal async void RunStartupRules()
    {
        var layout = Controls[0];
        if (!layout.Enabled || !rules.Any(rule => rule.StartOnSignIn))
            return;
        checking = true;
        layout.Enabled = false;
        status.Text = "Проверяю IP для программ с автозапуском…";
        try
        {
            string summary = await Task.Run(() => StartupRules.Run(rules, IpPolicy.ReadPublicAddress));
            if (!IsDisposed && !Disposing)
                status.Text = summary;
        }
        finally
        {
            checking = false;
            if (!IsDisposed && !Disposing)
                layout.Enabled = true;
        }
    }

    private async void CheckUpdates(object sender, EventArgs args)
    {
        var layout = Controls[0];
        bool installStarted = false;
        checking = true;
        layout.Enabled = false;
        status.Text = "Проверяю обновления на GitHub…";
        try
        {
            var update = await Task.Run(() => LauncherUpdate.Check());
            if (IsDisposed || Disposing)
                return;
            if (update == null)
            {
                status.Text = "У вас последняя версия v" + BuildInfo.Version + ".";
                return;
            }
            if (MessageBox.Show(this, "Доступна версия v" + update.Version + ". Скачать и установить?",
                                "Обновление IP-лаунчера", MessageBoxButtons.YesNo,
                                MessageBoxIcon.Question) != DialogResult.Yes)
            {
                status.Text = "Доступна версия v" + update.Version + ".";
                return;
            }
            status.Text = "Скачиваю обновление и проверяю SHA-256…";
            await Task.Run(() => update.DownloadAndStartInstaller());
            installStarted = true;
        }
        catch (Exception error)
        {
            if (!IsDisposed && !Disposing)
                ShowError("Не удалось обновить лаунчер.", error);
        }
        finally
        {
            checking = false;
            if (!IsDisposed && !Disposing)
            {
                if (installStarted)
                    Close();
                else
                    layout.Enabled = true;
            }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        // Finish any in-progress launch before releasing the single-instance lock.
        if (args.CloseReason == CloseReason.UserClosing && checking)
            args.Cancel = true;
        base.OnFormClosing(args);
    }

    private void ShowError(string message, Exception error)
    {
        status.Text = message;
        MessageBox.Show(this, message + Environment.NewLine + error.Message, Text,
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && icons != null)
            icons.Dispose();
    }
}

internal static class Program
{
    internal static readonly Icon AppIcon = ReadIcon();

    private static Icon ReadIcon()
    {
        using (var resource = typeof(Program).Assembly.GetManifestResourceStream("IpLaunch.ico"))
            return resource == null ? SystemIcons.Application : new Icon(resource);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == LauncherUpdate.ApplyArgument)
        {
            LauncherUpdate.Apply(args);
            return;
        }
        bool fromSignIn = args.Length == 1 && args[0] == WindowsStartup.Argument;
        bool afterUpdate = LauncherUpdate.Finish(args);
        bool first;
        string userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
        using (var instance = new Mutex(true, @"Global\IpLaunch-" + userSid, out first))
        {
            string openEventName = @"Local\IpLaunchShow-" + userSid;
            if (!first)
            {
                if (!fromSignIn && !LauncherTray.RequestOpen(openEventName))
                    MessageBox.Show("IP-лаунчер уже запущен. Проверьте область уведомлений Windows.", "IP-лаунчер");
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            using (var window = new LauncherWindow())
            using (var tray = new LauncherTray(window, openEventName, fromSignIn, afterUpdate))
                Application.Run(tray);
        }
    }
}
