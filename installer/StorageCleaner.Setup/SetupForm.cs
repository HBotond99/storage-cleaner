using System.Diagnostics;

namespace StorageCleaner.Setup;

/// <summary>One small window for both directions: confirm â†’ working â†’ done (or the problems that occurred).</summary>
internal sealed class SetupForm : Form
{
    public enum Mode { Install, Uninstall }

    private readonly Mode _mode;
    private readonly string _dir;
    private readonly Label _title = new() { AutoSize = true, Font = new Font("Segoe UI Semibold", 14f), Margin = new Padding(0, 0, 0, 8) };
    private readonly Label _text = new() { AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(0, 0, 0, 10) };
    private readonly CheckBox _option = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 6) };
    private readonly CheckBox _launch = new() { AutoSize = true, Text = "Start Storage Cleaner now", Checked = true, Visible = false };
    private readonly ProgressBar _progress = new() { Width = 560, Height = 14, Visible = false, Maximum = 1000 };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(560, 0), ForeColor = SystemColors.GrayText, Visible = false };
    private readonly Button _primary = new() { AutoSize = true, MinimumSize = new Size(100, 30) };
    private readonly Button _cancel = new() { AutoSize = true, MinimumSize = new Size(100, 30), Text = "Cancel", DialogResult = DialogResult.Cancel };
    private bool _done;

    public int ExitCode { get; private set; } = 1; // 1 = cancelled / failed

    public SetupForm(Mode mode, string dir)
    {
        _mode = mode;
        _dir = dir;
        Text = mode == Mode.Install ? $"Storage Cleaner {Installer.Version} Setup" : "Uninstall Storage Cleaner";
        Icon = Installer.AppIcon();
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        CancelButton = _cancel;

        var header = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0) };
        if (Installer.AppIcon() is { } icon)
            header.Controls.Add(new PictureBox { Image = new Icon(icon, 48, 48).ToBitmap(), Size = new Size(48, 48), SizeMode = PictureBoxSizeMode.Zoom, Margin = new Padding(0, 0, 14, 0) });
        var body = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0) };
        body.Controls.AddRange([_title, _text, _option, _progress, _status, _launch]);
        header.Controls.Add(body);

        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, Margin = new Padding(0, 16, 0, 0) };
        buttons.Controls.AddRange([_cancel, _primary]);
        var root = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(22, 20, 22, 16) };
        root.Controls.Add(header);
        root.Controls.Add(buttons);
        Controls.Add(root);

        _primary.Click += async (_, _) => await PrimaryAsync();
        if (mode == Mode.Install) ShowInstallConfirm(); else ShowUninstallConfirm();
    }

    private void ShowInstallConfirm()
    {
        var installed = Installer.FindInstalled();
        _title.Text = installed is null ? "Install Storage Cleaner" : $"Update Storage Cleaner {installed.Version} to {Installer.Version}";
        _text.Text = $"Storage Cleaner will be installed for your user account in:\n{_dir}\n\n" +
                     "No administrator rights are needed. A Start Menu shortcut is added, and it appears in Windows' list of installed apps, " +
                     "where it can be uninstalled." +
                     (installed is null ? "" : "\n\nYour settings, saved scans and Activity log are kept.");
        _option.Text = "Also create a desktop shortcut";
        _option.Checked = File.Exists(Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Installer.ShortcutName));
        _primary.Text = installed is null ? "Install" : "Update";
        if (Installer.OpenPayload() is { } p) p.Dispose();
        else
        {
            _text.Text = "This setup was built without the program files, so it cannot install. Build it with build-installer.ps1.";
            _primary.Enabled = false;
            _option.Visible = false;
        }
    }

    private void ShowUninstallConfirm()
    {
        _title.Text = "Uninstall Storage Cleaner?";
        _text.Text = $"Removes the program from {_dir}, its shortcuts, and its entry in Windows' installed-apps list.\n\n" +
                     "Your own files are not touched.";
        _option.Text = $"Also remove Storage Cleaner's settings, saved scans and Activity log\n({Installer.UserDataDir})";
        _option.Checked = false;
        _primary.Text = "Uninstall";
        AcceptButton = null;
        ActiveControl = _cancel;
    }

    private bool EnsureNotRunning()
    {
        while (Installer.RunningFrom(_dir).Count > 0)
        {
            var answer = MessageBox.Show(this, "Storage Cleaner is running. Close it, then press Retry.", Text,
                MessageBoxButtons.RetryCancel, MessageBoxIcon.Information);
            if (answer != DialogResult.Retry) return false;
        }
        return true;
    }

    private async Task PrimaryAsync()
    {
        if (_done)
        {
            if (_launch.Visible && _launch.Checked)
                Process.Start(new ProcessStartInfo(Path.Join(_dir, Installer.AppExe)) { UseShellExecute = true, WorkingDirectory = _dir });
            Close();
            return;
        }
        if (!EnsureNotRunning()) return;

        bool option = _option.Checked;
        _option.Visible = false;
        _primary.Enabled = _cancel.Enabled = false;
        ControlBox = false;
        _progress.Visible = _status.Visible = true;
        _title.Text = _mode == Mode.Install ? "Installingâ€¦" : "Uninstallingâ€¦";
        var progress = new Progress<(double Fraction, string Text)>(p =>
        {
            _progress.Value = (int)(p.Fraction * 1000);
            _status.Text = p.Text.Length > 90 ? "â€¦" + p.Text[^89..] : p.Text;
        });

        List<string> problems = [];
        string? error = null;
        try
        {
            if (_mode == Mode.Install)
            {
                string self = Environment.ProcessPath!;
                await Task.Run(() =>
                {
                    using var payload = Installer.OpenPayload()!;
                    Installer.Install(new InstallOptions { InstallDir = _dir, DesktopShortcut = option }, payload, self, progress);
                });
            }
            else
            {
                _progress.Style = ProgressBarStyle.Marquee;
                problems = await Task.Run(() => Installer.Uninstall(new InstallOptions { InstallDir = _dir }, option));
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        _done = true;
        ControlBox = true;
        _progress.Visible = false;
        _cancel.Visible = false;
        _primary.Enabled = true;
        _primary.Text = "Close";
        if (error is not null)
        {
            _title.Text = _mode == Mode.Install ? "Installation failed" : "Uninstall failed";
            _status.Text = "";
            _text.Text = error + (_mode == Mode.Install ? "\n\nNothing was changed in the existing installation." : "");
            return;
        }
        ExitCode = problems.Count == 0 ? 0 : 3;
        if (_mode == Mode.Install)
        {
            _title.Text = "Storage Cleaner is installed";
            _text.Text = $"Installed in {_dir}.\nFind it in the Start Menu as â€śStorage Cleanerâ€ť.";
            _status.Visible = false;
            _launch.Visible = true;
            _primary.Text = "Finish";
        }
        else if (problems.Count == 0)
        {
            _title.Text = "Storage Cleaner was uninstalled";
            _text.Text = option ? "The program and its data were removed." : $"The program was removed. Its data in {Installer.UserDataDir} was kept.";
            _status.Visible = false;
        }
        else
        {
            _title.Text = "Uninstalled with problems";
            _text.Text = string.Join("\n\n", problems);
            _status.Visible = false;
        }
    }
}
