using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class SetupWindow : Form
{
    private static readonly Color Canvas = Color.FromArgb(17, 20, 29);
    private static readonly Color Surface = Color.FromArgb(26, 32, 47);
    private static readonly Color Line = Color.FromArgb(56, 66, 91);
    private static readonly Color Ink = Color.FromArgb(241, 243, 252);
    private static readonly Color Muted = Color.FromArgb(184, 193, 213);
    private static readonly Color Accent = Color.FromArgb(169, 185, 255);
    private static readonly Color Destructive = Color.FromArgb(255, 182, 186);
    private readonly bool uninstall;
    private readonly bool update;
    private readonly Action operation;
    private readonly Action launch;
    private readonly Label heading;
    private readonly Label description;
    private readonly Label detailTitle;
    private readonly Label detailText;
    private readonly Label footer;
    private readonly ProgressBar progress;
    private readonly Button primary;
    private readonly Button secondary;
    private bool busy;
    private bool complete;
    public int ExitCode { get; private set; }
    public bool Confirmed { get; private set; }

    internal SetupWindow(bool uninstall, string version, string directory, Action operation, Action launch,
        bool startImmediately, bool update = false, string runtimePage = null)
    {
        this.uninstall = uninstall;
        this.update = update;
        this.operation = operation;
        this.launch = launch;
        Text = uninstall ? "Uninstall DiskScope" : runtimePage == null ? "DiskScope Setup" : "DiskScope Setup Lite";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = new Font("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(640, 398);
        MinimumSize = new Size(620, 420);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        BackColor = Canvas;
        ForeColor = Ink;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(32, 24, 32, 20),
            ColumnCount = 1, RowCount = 6 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int height in new[] { 58, 48, 66, 90 })
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        Controls.Add(layout);

        var brand = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        brand.Controls.Add(new PictureBox { Image = Icon.ToBitmap(), Size = new Size(40, 40),
            SizeMode = PictureBoxSizeMode.Zoom, Margin = new Padding(0, 0, 10, 0) });
        var name = Copy("DiskScope", 17, FontStyle.Bold, Ink);
        name.AutoSize = true;
        name.Margin = new Padding(0, 5, 10, 0);
        brand.Controls.Add(name);
        var number = Copy("v" + version, 9, FontStyle.Regular, Accent);
        number.AutoSize = true;
        number.Margin = new Padding(0, 12, 0, 0);
        brand.Controls.Add(number);
        layout.Controls.Add(brand, 0, 0);

        heading = Copy(uninstall ? "Remove DiskScope?" : update ? "Update DiskScope" : "Install DiskScope",
            25, FontStyle.Bold, Ink);
        layout.Controls.Add(heading, 0, 1);
        description = Copy(uninstall
            ? "Remove the app and its Start menu shortcut from this Windows account."
            : update ? "Replace the installed version. Your saved scan and preferences will be kept."
            : "Explore disk usage, find large files, and see what is filling your drives.", 11, FontStyle.Regular, Muted);
        description.Padding = new Padding(0, 5, 0, 0);
        layout.Controls.Add(description, 0, 2);

        var card = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Surface,
            Padding = new Padding(14, 10, 14, 8), Margin = new Padding(0), ColumnCount = 1, RowCount = 2 };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        card.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        card.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        detailTitle = Copy(uninstall ? "Kept on this PC" : "Installation folder", 10, FontStyle.Bold, Accent);
        detailText = Copy(uninstall ? "Your saved scan, preferences, and exported reports." : directory, 10, FontStyle.Regular, Ink);
        detailText.AutoEllipsis = true;
        card.Controls.Add(detailTitle, 0, 0);
        card.Controls.Add(detailText, 0, 1);
        layout.Controls.Add(card, 0, 3);

        progress = new ProgressBar { Dock = DockStyle.Top, Height = 7, Margin = new Padding(0, 8, 0, 0),
            Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 28, Visible = false, AccessibleName = "Operation in progress" };
        layout.Controls.Add(progress, 0, 4);

        var actions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0) };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 106));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 144));
        footer = Copy(uninstall ? "" : "Installs for this Windows account", 9, FontStyle.Regular, Muted);
        footer.TextAlign = ContentAlignment.MiddleLeft;
        if (runtimePage == null)
            actions.Controls.Add(footer, 0, 0);
        else
        {
            var runtime = new LinkLabel
            {
                Text = "Get .NET 10 Desktop Runtime (x64)", Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft, LinkColor = Accent, ActiveLinkColor = Color.White,
                VisitedLinkColor = Accent
            };
            runtime.LinkClicked += (sender, args) =>
            {
                try { using (Process.Start(new ProcessStartInfo(runtimePage) { UseShellExecute = true })) { } }
                catch (Exception error) { detailText.Text = error.Message; }
            };
            actions.Controls.Add(runtime, 0, 0);
        }
        secondary = CreateButton("&Cancel", false);
        secondary.Click += (sender, args) => Close();
        actions.Controls.Add(secondary, 1, 0);
        primary = CreateButton(uninstall ? "&Uninstall" : update ? "&Update" : "&Install", true);
        primary.Click += PrimaryClick;
        actions.Controls.Add(primary, 2, 0);
        layout.Controls.Add(actions, 0, 5);
        CancelButton = secondary;
        ActiveControl = uninstall ? secondary : primary;
        AcceptButton = uninstall ? secondary : primary;
        if (startImmediately)
            Shown += async (sender, args) => await RunOperation();
    }

    private static Label Copy(string value, float size, FontStyle style, Color color)
    {
        return new Label { Text = value, Font = new Font("Segoe UI", size, style), ForeColor = color,
            Dock = DockStyle.Fill, Margin = new Padding(0), UseMnemonic = false };
    }

    private Button CreateButton(string value, bool primaryButton)
    {
        Color background = primaryButton ? (uninstall ? Destructive : Accent) : Surface;
        var button = new Button { Text = value, Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat,
            BackColor = background, ForeColor = primaryButton ? Canvas : Ink, UseVisualStyleBackColor = false,
            Margin = new Padding(8, 3, 0, 3), Font = new Font("Segoe UI Semibold", 10) };
        button.FlatAppearance.BorderColor = primaryButton ? background : Line;
        button.FlatAppearance.MouseOverBackColor = primaryButton ? Color.White : Line;
        return button;
    }

    private async void PrimaryClick(object sender, EventArgs args)
    {
        if (operation == null)
        {
            Confirmed = true;
            Close();
            return;
        }
        if (complete)
        {
            if (launch != null)
            {
                try { launch(); }
                catch (Exception exception)
                {
                    description.Text = "DiskScope is installed. Open it from the Start menu or try again.";
                    detailTitle.Text = "Could not open DiskScope";
                    detailText.Text = exception.Message;
                    return;
                }
            }
            Close();
            return;
        }
        await RunOperation();
    }

    private async Task RunOperation()
    {
        if (busy)
            return;
        busy = true;
        heading.Text = uninstall ? "Removing DiskScope" : update ? "Updating DiskScope" : "Installing DiskScope";
        description.Text = uninstall ? "Removing the app and its shortcut." : "Copying application files and creating the Start menu shortcut.";
        primary.Enabled = secondary.Enabled = false;
        progress.Visible = true;
        try
        {
            await RunOnStaThread(operation);
            complete = true;
            ExitCode = 0;
            heading.Text = uninstall ? "DiskScope removed" : "DiskScope is ready";
            description.Text = uninstall
                ? "The app and its shortcut were removed from this Windows account."
                : "Open DiskScope now or find it in the Start menu.";
            detailTitle.Text = uninstall ? "Files kept" : "Installation complete";
            if (!uninstall)
                detailText.Text = "DiskScope is available from the Start menu.";
            else
                detailText.Text = "Your saved scan, preferences, and exported reports.";
            primary.Text = launch != null ? "&Open DiskScope" : "&Done";
            secondary.Text = "&Close";
            secondary.Visible = launch != null;
            AcceptButton = primary;
        }
        catch (Exception exception)
        {
            ExitCode = 1;
            heading.Text = uninstall ? "Could not remove DiskScope" : "Could not install DiskScope";
            description.Text = "Review the details below, then retry.";
            detailTitle.Text = "What happened";
            detailText.Text = exception.Message;
            primary.Text = "&Retry";
        }
        finally
        {
            busy = false;
            progress.Visible = false;
            primary.Enabled = secondary.Enabled = true;
            ActiveControl = primary;
        }
    }

    private static Task RunOnStaThread(Action action)
    {
        var completion = new TaskCompletionSource<bool>();
        var worker = new Thread(() =>
        {
            try { action(); completion.SetResult(true); }
            catch (Exception exception) { completion.SetException(exception); }
        });
        worker.SetApartmentState(ApartmentState.STA);
        worker.IsBackground = true;
        worker.Start();
        return completion.Task;
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        if (busy && args.CloseReason == CloseReason.UserClosing)
            args.Cancel = true;
        base.OnFormClosing(args);
    }
}
