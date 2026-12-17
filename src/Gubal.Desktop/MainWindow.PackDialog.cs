using GubalLibrary;

namespace GubalDesktop;

internal sealed partial class MainWindow
{
    private string? ShowPackDialog(string code, string initial, PackManifest? manifest,
        bool relocate = false, bool diskFull = false)
    {
        var custom = code == CustomPackCode;
        var current = custom ? settings.CustomPackFolder : store.LanguageFolder(code, PackStorageFolder(code));
        using var titleFont = new Font(Font.FontFamily, 15, FontStyle.Bold);
        using var pathTip = new ToolTip();
        using var valueFont = new Font(Font, FontStyle.Bold);
        using var dialog = new Form
        {
            Text = UiText.Get("PackDialogTitle"), Icon = Icon, Font = Font, BackColor = background, ForeColor = foreground,
            StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, RowCount = 7,
            MinimumSize = new Size(LogicalToDeviceUnits(680), 0), Margin = Padding.Empty,
            Padding = new Padding(LogicalToDeviceUnits(16)) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        dialog.Controls.Add(layout);

        Label Caption(string text, Color color, Font? font = null) => new()
        {
            Text = text, AutoSize = true, Font = font ?? Font, ForeColor = color, UseMnemonic = false,
            Anchor = AnchorStyles.Left, Margin = new Padding(0, 3, 0, 3),
        };
        void Row(Control control, int row)
        {
            layout.Controls.Add(control, 0, row);
            layout.SetColumnSpan(control, 2);
        }
        var header = new TableLayoutPanel { AutoSize = true, ColumnCount = custom ? 2 : 5, RowCount = 1,
            Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var flag = new PictureBox { Image = custom ? null : Flag(code), Size = LogicalToDeviceUnits(new Size(32, 21)),
            SizeMode = PictureBoxSizeMode.Zoom, Anchor = AnchorStyles.Left };
        if (custom) flag.Paint += (_, e) =>
        {
            using var brush = new SolidBrush(gold);
            e.Graphics.FillRectangle(brush, 0, 0, flag.Width / 2, flag.Height / 3);
            e.Graphics.FillRectangle(brush, 0, flag.Height / 5, flag.Width, flag.Height - flag.Height / 5);
            using var edge = new Pen(background, LogicalToDeviceUnits(2));
            e.Graphics.DrawLine(edge, 0, flag.Height / 3, flag.Width, flag.Height / 3);
        };
        header.Controls.Add(flag, 0, 0);
        var title = Caption(custom ? UiText.Get("CustomPack") : KnownPacks.ForCode(code)!.Value.Name, gold, titleFont);
        title.Margin = new Padding(10, 0, 16, 0);
        header.Controls.Add(title, 1, 0);
        Label Metric(int column, string key, long? bytes)
        {
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var group = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Margin = new Padding(16, 0, 0, 0) };
            group.Controls.Add(Caption(UiText.Get(key), muted));
            var value = Caption(PackStorage.FormatBytes(bytes), foreground, valueFont);
            value.MinimumSize = new Size(TextRenderer.MeasureText("999.99 GB", valueFont).Width, 0);
            group.Controls.Add(value);
            header.Controls.Add(group, column, 0);
            return value;
        }
        Label? free = null;
        if (!custom)
        {
            Metric(2, "DownloadSize", manifest?.DownloadBytes);
            Metric(3, "InstalledSize", manifest?.InstalledBytes);
            free = Metric(4, "FreeSpace", null);
        }
        Row(header, 0);
        Row(new Panel { BackColor = Color.FromArgb(65, 72, 81), Height = 1, Dock = DockStyle.Top,
            Margin = new Padding(0, 0, 0, 10) }, 1);
        var caption = UiText.Get(custom ? "CustomPackFolder" : "InstallFolder");
        Row(Caption(caption, foreground), 2);
        var path = new TextBox { Text = initial, AccessibleName = caption, Anchor = AnchorStyles.Left | AnchorStyles.Right,
            BackColor = background, ForeColor = foreground, BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(0, 0, 10, 0), TabIndex = 0 };
        var browse = new Button { Text = UiText.Get(custom ? "BrowseFolder" : "ChangeFolder"), TabIndex = 1 };
        Style(browse);
        layout.Controls.Add(path, 0, 3);
        layout.Controls.Add(browse, 1, 3);
        var detail = Caption("", errorColor);
        detail.MinimumSize = new Size(0, Font.Height);
        detail.MaximumSize = new Size(LogicalToDeviceUnits(620), 0);
        Row(detail, 4);
        Row(Caption("⚠  " + UiText.Get("PackStartNotice"), errorColor), 5);
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 12, 0, 0) };
        var back = new Button { Text = UiText.Get("Cancel"), DialogResult = DialogResult.Cancel, Anchor = AnchorStyles.None };
        var confirm = new Button { Text = UiText.Get(custom ? "UseCustomPack" : "InstallPack"),
            DialogResult = DialogResult.OK, Enabled = false };
        Style(back);
        Style(confirm, true);
        back.Height = confirm.Height;
        void SetReady(bool ready)
        {
            confirm.Enabled = ready;
            confirm.BackColor = ready ? gold : Color.FromArgb(148, 153, 160);
            confirm.FlatAppearance.BorderColor = confirm.BackColor;
        }
        actions.Controls.Add(back);
        actions.Controls.Add(confirm);
        Row(actions, 6);
        dialog.CancelButton = back;
        dialog.AcceptButton = confirm;

        string? selected = null;
        var revision = 0;
        async Task ValidateAsync(bool edited)
        {
            var check = ++revision;
            selected = null;
            SetReady(false);
            detail.Text = string.Empty;
            detail.ForeColor = errorColor;
            if (free is not null) { free.Text = "…"; free.ForeColor = foreground; }
            var input = path.Text.Trim();
            pathTip.SetToolTip(path, input);
            if (edited) await Task.Delay(300);
            if (dialog.IsDisposed || check != revision) return;
            var result = await Task.Run(() => InspectPackFolder(input, code, current, manifest));
            if (dialog.IsDisposed || check != revision) return;
            if (free is not null)
            {
                free.Text = PackStorage.FormatBytes(result.Space?.AvailableBytes);
                free.ForeColor = result.Space is { Insufficient: true } ? errorColor : foreground;
            }
            if (result.Error is not null) { detail.Text = result.Error; return; }
            if (diskFull && !edited) { detail.Text = UiText.Get("InsufficientDiskSpace"); return; }
            if (result.Local is { } local)
            {
                detail.ForeColor = muted;
                detail.Text = $"{KnownPacks.ForCode(local.Language)?.Name ?? local.DisplayName} · {local.TranslationVersion}";
            }
            selected = result.Path;
            SetReady(!relocate || !string.Equals(selected, current, StringComparison.OrdinalIgnoreCase));
        }
        dialog.Shown += async (_, _) =>
        {
            browse.Focus();
            path.Select(0, 0);
            path.ScrollToCaret();
            await ValidateAsync(false);
        };
        path.TextChanged += async (_, _) => await ValidateAsync(true);
        browse.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog
            {
                Description = UiText.Get(custom ? "CustomPackFolder" : "ChooseInstallFolder"),
                UseDescriptionForTitle = true, ShowNewFolderButton = !custom,
                SelectedPath = Directory.Exists(path.Text) ? path.Text : string.Empty,
            };
            if (picker.ShowDialog(dialog) != DialogResult.OK) return;
            path.Text = custom ? picker.SelectedPath : PackStorage.InstallationFolder(picker.SelectedPath, DesktopStore.SuggestedFolder(code));
        };
        return dialog.ShowDialog(this) == DialogResult.OK ? selected : null;
    }

    private sealed record PackFolderCheck(string? Path = null, PackStorageStatus? Space = null,
        PackManifest? Local = null, string? Error = null);

    private static PackFolderCheck InspectPackFolder(string input, string code, string current, PackManifest? manifest)
    {
        var custom = code == CustomPackCode;
        var invalidMessage = UiText.Get(custom ? "InvalidLocal" : "InvalidPackFolder");
        var invalid = new PackFolderCheck(Error: invalidMessage);
        try
        {
            var folder = PackStorage.NormalizeFolder(input);
            if (folder is null) return invalid;
            if (custom)
            {
                var (local, error) = PackStorage.ReadLocalPack(folder, invalidMessage, UiText.Get("NoPages"));
                return new(folder, Local: local, Error: error);
            }
            if (!(string.Equals(folder, current, StringComparison.OrdinalIgnoreCase) && IsLegacyPack(folder, code))
                && !PackStorage.CanInstall(folder, DesktopStore.Marker(code))) return invalid;
            var space = PackStorage.Check(folder, manifest) ?? PackStorage.Check(folder, 0);
            if (space.Error is not null) return new(Error: UiText.Get("DiskSpaceUnknown"));
            return new(folder, space, Error: space.Insufficient
                ? UiText.Format("DiskRequired", PackStorage.FormatBytes(space.RequiredBytes)) : null);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return invalid;
        }
    }
}
