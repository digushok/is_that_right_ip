using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class LauncherStyle
{
    internal static readonly Color Ink = Color.FromArgb(32, 46, 62);
    internal static readonly Color Surface = Color.FromArgb(242, 246, 248);
    private static readonly Color Accent = Color.FromArgb(9, 103, 106);

    internal static TableLayoutPanel Layout(int padding, int stretchRow)
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(padding), ColumnCount = 1
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int row = 0; row < 12; row++)
            panel.RowStyles.Add(new RowStyle(row == stretchRow ? SizeType.Percent : SizeType.AutoSize, 100));
        return panel;
    }

    internal static Label Label(string text, int size, bool bold)
    {
        return new Label
        {
            Text = text, AutoSize = true, ForeColor = Ink,
            Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular),
            Margin = new Padding(0, 4, 10, 7), Anchor = AnchorStyles.Left
        };
    }

    internal static Button Button(string text, EventHandler click, bool primary = false)
    {
        var button = new Button
        {
            Text = text, AutoSize = true, Padding = new Padding(12, 5, 12, 5),
            Margin = new Padding(0, 3, 8, 3), FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Accent : Color.White,
            ForeColor = primary ? Color.White : Ink, UseVisualStyleBackColor = false
        };
        button.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(194, 206, 214);
        button.EnabledChanged += delegate
        {
            button.BackColor = button.Enabled && primary ? Accent : button.Enabled ? Color.White : Surface;
            button.ForeColor = button.Enabled && primary ? Color.White : Ink;
        };
        button.Click += click;
        return button;
    }

    internal static FlowLayoutPanel Buttons(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        panel.Controls.AddRange(controls);
        return panel;
    }

    internal static ListView List()
    {
        return new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false,
            HideSelection = false, ShowItemToolTips = true, BorderStyle = BorderStyle.None,
            BackColor = Color.White, ForeColor = Ink, HeaderStyle = ColumnHeaderStyle.Nonclickable
        };
    }
}

internal static class AppCatalog
{
    internal static List<LaunchRule> Read()
    {
        var locations = new[]
        {
            Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms,
            Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory
        };
        return Read(locations.Select(Environment.GetFolderPath), true);
    }

    internal static List<LaunchRule> Read(IEnumerable<string> locations, bool includeOpenWindows = false)
    {
        var apps = new Dictionary<string, LaunchRule>(StringComparer.OrdinalIgnoreCase);
        object shell = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            foreach (string folder in locations.Where(Directory.Exists))
            foreach (string link in FindLinks(folder))
            {
                var app = ReadShortcut(shell, link);
                if (app != null && !apps.ContainsKey(app.ProgramPath))
                    apps.Add(app.ProgramPath, app);
            }
        }
        catch (COMException) { }
        catch (TargetInvocationException) { }
        finally
        {
            if (shell != null)
                Marshal.FinalReleaseComObject(shell);
        }
        if (includeOpenWindows)
            AddOpenWindows(apps);
        return apps.Values.OrderByDescending(app => app.IsOpen)
                   .ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static void AddOpenWindows(Dictionary<string, LaunchRule> apps)
    {
        int currentId;
        int currentSession;
        using (var current = Process.GetCurrentProcess())
        {
            currentId = current.Id;
            currentSession = current.SessionId;
        }
        foreach (var process in Process.GetProcesses())
        using (process)
        {
            try
            {
                if (process.Id == currentId || process.SessionId != currentSession ||
                    process.MainWindowHandle == IntPtr.Zero)
                    continue;
                var module = process.MainModule;
                string path = module == null ? null : module.FileName;
                if (!String.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(path))
                    continue;
                string fileName = Path.GetFileName(path);
                // This host displays other apps' windows and is not their executable.
                if (String.Equals(fileName, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
                    continue;
                LaunchRule app;
                if (!apps.TryGetValue(path, out app))
                {
                    app = new LaunchRule
                    {
                        ProgramPath = path,
                        DisplayName = module.FileVersionInfo.FileDescription
                    };
                    apps.Add(path, app);
                }
                app.IsOpen = true;
            }
            catch (Win32Exception) { }
            catch (InvalidOperationException) { }
            catch (NotSupportedException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static IEnumerable<string> FindLinks(string folder)
    {
        string[] files;
        string[] directories;
        try
        {
            files = Directory.GetFiles(folder, "*.lnk");
            directories = Directory.GetDirectories(folder);
        }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }

        foreach (string file in files)
            yield return file;
        foreach (string subfolder in directories)
        {
            if (!IsOrdinaryFolder(subfolder))
                continue;
            foreach (string file in FindLinks(subfolder))
                yield return file;
        }
    }

    private static bool IsOrdinaryFolder(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static LaunchRule ReadShortcut(object shell, string link)
    {
        object shortcut = null;
        try
        {
            shortcut = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod,
                                                     null, shell, new object[] { link });
            string target = Environment.ExpandEnvironmentVariables(Property(shortcut, "TargetPath"));
            if (!String.Equals(Path.GetExtension(target), ".exe", StringComparison.OrdinalIgnoreCase) ||
                !Path.IsPathRooted(target) || !File.Exists(target))
                return null;
            return new LaunchRule
            {
                DisplayName = Path.GetFileNameWithoutExtension(link),
                ProgramPath = Path.GetFullPath(target),
                Arguments = Property(shortcut, "Arguments"),
                StartIn = Environment.ExpandEnvironmentVariables(Property(shortcut, "WorkingDirectory"))
            };
        }
        catch (TargetInvocationException) { return null; }
        catch (COMException) { return null; }
        catch (ArgumentException) { return null; }
        finally
        {
            if (shortcut != null)
                Marshal.FinalReleaseComObject(shortcut);
        }
    }

    private static string Property(object shortcut, string name)
    {
        return (string)shortcut.GetType().InvokeMember(name, BindingFlags.GetProperty, null, shortcut, null)
            ?? String.Empty;
    }
}

internal sealed class AppPicker : Form
{
    private List<LaunchRule> apps = new List<LaunchRule>();
    private readonly TextBox search = new TextBox();
    private readonly ListView results = LauncherStyle.List();
    private readonly AppIcons icons;
    private readonly Label feedback = new Label();
    private readonly Button choose;
    private readonly Button refresh;
    private readonly Func<List<LaunchRule>> readCatalog;
    private bool loading;
    private bool loadFailed;

    internal LaunchRule SelectedApp { get; private set; }

    internal AppPicker(Func<List<LaunchRule>> readCatalog = null)
    {
        this.readCatalog = readCatalog ?? AppCatalog.Read;
        Text = "Выбор программы";
        Icon = Program.AppIcon;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(760, 490);
        MinimumSize = new Size(580, 420);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 11);
        BackColor = LauncherStyle.Surface;
        ShowInTaskbar = false;
        MinimizeBox = false;

        var layout = LauncherStyle.Layout(22, 3);
        Controls.Add(layout);
        layout.Controls.Add(LauncherStyle.Label("Выберите программу", 21, true));
        layout.Controls.Add(LauncherStyle.Label("Поиск по названию или имени файла", 11, true));
        search.Dock = DockStyle.Top;
        search.Margin = new Padding(0, 0, 0, 10);
        search.TextChanged += delegate { ApplyFilter(); };
        layout.Controls.Add(search);
        results.Columns.Add("Программа", 260);
        results.Columns.Add("Файл", 350);
        results.Columns.Add("Состояние", 115);
        icons = new AppIcons(results);
        results.Resize += delegate
        {
            int width = Math.Max(200, results.ClientSize.Width - SystemInformation.VerticalScrollBarWidth);
            results.Columns[0].Width = width * 42 / 100;
            results.Columns[2].Width = Math.Max(105, width * 19 / 100);
            results.Columns[1].Width = Math.Max(50, width - results.Columns[0].Width - results.Columns[2].Width);
        };
        results.SelectedIndexChanged += delegate { choose.Enabled = results.SelectedItems.Count > 0; };
        results.DoubleClick += SelectApp;
        layout.Controls.Add(results);
        feedback.AutoSize = true;
        feedback.Margin = new Padding(0, 9, 0, 9);
        feedback.Text = "Ищу открытые программы и ярлыки…";
        layout.Controls.Add(feedback);
        choose = LauncherStyle.Button("Выбрать", SelectApp, true);
        choose.Enabled = false;
        refresh = LauncherStyle.Button("Обновить список", LoadCatalog);
        var cancel = LauncherStyle.Button("Отмена", delegate { DialogResult = DialogResult.Cancel; });
        layout.Controls.Add(LauncherStyle.Buttons(choose,
            refresh, LauncherStyle.Button("Указать .exe вручную…", Browse), cancel));
        ActiveControl = search;
        AcceptButton = choose;
        CancelButton = cancel;
        Shown += LoadCatalog;
    }

    private async void LoadCatalog(object sender, EventArgs args)
    {
        if (loading)
            return;
        loading = true;
        loadFailed = false;
        choose.Enabled = false;
        refresh.Enabled = false;
        results.Enabled = false;
        feedback.Text = "Ищу открытые программы и ярлыки…";
        try { apps = await Task.Run(readCatalog); }
        catch (COMException) { loadFailed = true; }
        catch (TargetInvocationException) { loadFailed = true; }
        catch (Win32Exception) { loadFailed = true; }
        if (IsDisposed || Disposing)
            return;
        loading = false;
        refresh.Enabled = true;
        results.Enabled = true;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        if (loading)
            return;
        string query = search.Text.Trim();
        var matches = apps.Where(app =>
            app.Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
            Path.GetFileName(app.ProgramPath).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            .ToArray();
        results.BeginUpdate();
        try
        {
            results.Items.Clear();
            foreach (var app in matches)
                results.Items.Add(new ListViewItem(new[] { app.Name, Path.GetFileName(app.ProgramPath), app.IsOpen ? "Открыта" : "" })
                    { Tag = app, ToolTipText = app.ProgramPath, ImageIndex = icons.ForPath(app.ProgramPath) });
            if (results.Items.Count > 0)
                results.Items[0].Selected = true;
        }
        finally { results.EndUpdate(); }
        choose.Enabled = results.SelectedItems.Count > 0;
        feedback.Text = loadFailed ? "Список недоступен. Можно указать .exe вручную."
            : matches.Length == 0 ? "Совпадений нет. Попробуйте другое название или укажите .exe."
            : String.Format("Найдено: {0} · Открыто: {1}", matches.Length, matches.Count(app => app.IsOpen));
    }

    private void SelectApp(object sender, EventArgs args)
    {
        if (loading || results.SelectedItems.Count != 1)
            return;
        SelectedApp = (LaunchRule)results.SelectedItems[0].Tag;
        DialogResult = DialogResult.OK;
    }

    private void Browse(object sender, EventArgs args)
    {
        using (var picker = new OpenFileDialog { Filter = "Программы (*.exe)|*.exe", CheckFileExists = true })
        {
            if (picker.ShowDialog(this) != DialogResult.OK)
                return;
            SelectedApp = new LaunchRule { ProgramPath = picker.FileName };
            DialogResult = DialogResult.OK;
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && icons != null)
            icons.Dispose();
    }
}
