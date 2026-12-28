using System.Drawing.Drawing2D;
using System.Drawing.Text;
using SteamFrame.Core;

namespace CodecSwapper;

public sealed record DisplayView(bool Hud, bool Right, bool AutoShow, bool Recording,
    bool? Sharpen, int? Strength, bool? Graphs, bool? Qos, string Output);

public sealed record ProfileView(StreamCodec Active, StreamCodec Selected, StreamProfile Profile, StreamProfile Saved,
    bool Busy, bool Av1Available, bool Blocked, int? DriverCap, string Notice, int Width, int? PendingWidth = null, bool? LinksAllowed = null, DisplayView? Display = null, bool LiveBandwidth = false, bool CanCheckFrame = false)
{
    public bool EncoderChanged => Profile.RateControl != Saved.RateControl || Profile.Preset != Saved.Preset ||
        Profile.VbvFrames != Saved.VbvFrames || Profile.MultiPass != Saved.MultiPass;
    public bool LinksChanged => Profile.MultipleLinks.HasValue && Profile.MultipleLinks != Saved.MultipleLinks;
    public bool LiveAv1Rate => LiveBandwidth && Active == StreamCodec.Av1 && Selected == Active &&
        !PendingWidth.HasValue && Profile == (Saved with { ManualMbps = Profile.ManualMbps, Automatic = Profile.Automatic });
    public bool FullRestart => (Active == StreamCodec.Av1 || Selected == StreamCodec.Av1) && !LiveAv1Rate;
    public bool Restart => PendingWidth.HasValue || FullRestart || Selected != Active || LinksChanged || (EncoderChanged && (Selected == StreamCodec.H264 || Profile.Automatic));
    public bool CanApply => !Busy && !Blocked && Profile.Valid && (Selected != StreamCodec.Av1 || Av1Available) &&
        (PendingWidth.HasValue || Selected != Active || Profile != Saved);
    public string ActionLabel => !Restart ? "Apply" : FullRestart ? "Restart SteamVR" : "Restart stream";
}

public sealed record ProfileControl(string Key, int Value, Rectangle Bounds, string Text, bool Active, bool Enabled);

/// <summary>Shared layout and hit testing for desktop pixels and dashboard mouse events.</summary>
public static class ProfilePanel
{
    public const int W = 1060, H = 850;
    private const int Left = 258, Right = W - 38;
    public static string Name(StreamCodec codec) => codec switch { StreamCodec.H264 => "H.264", StreamCodec.Av1 => "AV1", _ => "HEVC" };
    public static StreamProfile Change(ProfileView v, string key, int value)
    {
        var p = v.Profile;
        return key switch
        {
            "auto" => p with { Automatic = value == 1 },
            "slider" when !p.Automatic => p with { ManualMbps = Math.Clamp(value, 25, 500) },
            "step" when !p.Automatic => p with { ManualMbps = Math.Clamp(p.ManualMbps + Math.Sign(value), 25, 500) },
            "links" => p with { MultipleLinks = value < 0 ? null : value == 1 },
            "rate" => p with { RateControl = value == 1 ? "cbr" : "vbr" },
            "preset" => p with { Preset = value },
            "vbv" => p with { VbvFrames = Math.Clamp(p.VbvFrames + Math.Sign(value), 1, 16) },
            "passes" => p with { MultiPass = value },
            "depth" when v.Selected == StreamCodec.Av1 => p with { OutputDepth = value },
            "gop" when v.Selected == StreamCodec.Av1 => p with { GopSeconds = value },
            "reset" => StreamProfile.Default(v.Selected),
            _ => p
        };
    }

    public static List<ProfileControl> Controls(ProfileView v)
    {
        List<ProfileControl> result = [];
        var p = v.Profile;
        var enabled = !v.Busy && !v.Blocked;
        void Row(int y, string key, int selected, string[] labels, int offset = 0, int x = Left, int right = Right)
        {
            var span = (right - x + 8) / labels.Length;
            for (int i = 0; i < labels.Length; ++i)
                result.Add(new(key, i + offset, new(x + i * span, y, span - 8, 48), labels[i], selected == i + offset, enabled));
        }
        result.Add(new("page", v.Display == null ? 1 : 0, new(779, 16, 243, 48),
            v.Display == null ? "Display & HUD" : "Back to codecs", false, !v.Busy));
        if (v.Display is { } display)
        {
            int Index(bool? flag) => flag == null ? -1 : flag.Value ? 1 : 0;
            Row(94, "sharpen", Index(display.Sharpen), ["Off", "On"]);
            result.Add(new("strength", -1, new(Left, 154, 76, 48), "−", false, enabled && display.Strength is > 0));
            result.Add(new("strength", 1, new(Left + 220, 154, 76, 48), "+", false, enabled && display.Strength is < 100));
            Row(214, "graphs", Index(display.Graphs), ["Off", "On"]);
            Row(274, "qos", Index(display.Qos), ["Off", "On"]);
            Row(350, "hud", Index(display.Hud), ["Hidden", "Visible"]);
            Row(410, "hand", Index(display.Right), ["Left", "Right"]);
            Row(470, "autoshow", Index(display.AutoShow), ["Off", "On"]);
            Row(530, "record", Index(display.Recording), ["Off", "Record stats"]);
            result.Add(new("counters", 0, new(38, 764, 285, 58), "Reset frame counters", false, enabled));
            return result;
        }
        Row(94, "codec", (int)v.Selected, ["HEVC", "H.264", "AV1"]);
        Row(154, "auto", p.Automatic ? 1 : 0, ["Manual", "Auto · Steam Link"]);
        result.Add(new("step", -1, new(Left, 214, 62, 48), "−", false, enabled && !p.Automatic));
        result.Add(new("slider", p.ManualMbps, new(Left + 74, 214, Right - Left - 148, 48), "", false, enabled && !p.Automatic));
        result.Add(new("step", 1, new(Right - 62, 214, 62, 48), "+", false, enabled && !p.Automatic));
        Row(274, "links", p.MultipleLinks is bool b ? b ? 1 : 0 : -1, ["Follow Steam Link", "Off", "Allow"], -1);
        Row(350, "rate", p.RateControl == "cbr" ? 1 : 0, ["VBR", "CBR"]);
        Row(410, "preset", p.Preset, ["P1", "P2", "P3", "P4", "P5", "P6", "P7"], 1);
        result.Add(new("vbv", -1, new(Left, 470, 76, 48), "−", false, enabled && p.VbvFrames > 1));
        result.Add(new("vbv", 1, new(Left + 220, 470, 76, 48), "+", false, enabled && p.VbvFrames < 16));
        Row(470, "passes", p.MultiPass, ["Off", "¼ res", "Full"], 0, 691);
        if (v.Selected == StreamCodec.Av1)
        {
            Row(530, "depth", p.OutputDepth == 10 ? 1 : 0, ["8-bit", "10-bit"], 0, Left, 556);
            Row(530, "gop", p.GopSeconds, ["1 s", "2 s", "3 s"], 1, 691);
        }
        else if (v.Active == v.Selected && v.Width > 0)
        {
            if (v.Selected == StreamCodec.Hevc)
                result.Add(new("width", 0, new(576, 530, 211, 48), "Auto width", v.PendingWidth == 0, enabled));
            foreach (var dir in new[] { -1, 1 })
            {
                var width = (v.PendingWidth is > 0 ? v.PendingWidth.Value : v.Width) + dir * StreamWidth.Step;
                var max = v.Selected == StreamCodec.H264 ? StreamWidth.H264Limit : StreamWidth.Maximum;
                result.Add(new("width", width, new(dir < 0 ? Left : Left + 220, 530, 76, 48), dir < 0 ? "−" : "+", false,
                    enabled && width >= StreamWidth.Minimum && width <= max));
            }
        }
        result.Add(new("reset", 0, new(38, 764, 176, 58), "Defaults", false, enabled));
        result.Add(new("discard", 0, new(232, 764, 176, 58), "Discard", false, !v.Busy));
        result.Add(new("later", 0, new(426, 764, 176, 58), "Later", false, !v.Busy));
        if (v.Blocked && v.CanCheckFrame)
            result.Add(new("check-frame", 0, new(628, 764, 394, 58), v.Busy ? "Checking…" : "Check Frame", true, !v.Busy));
        else
            result.Add(new(v.Restart ? "restart" : "apply", 0, new(628, 764, 394, 58), v.Busy ? "Please wait…" : v.ActionLabel, true, v.CanApply));
        return result;
    }

    public static int Slider(Rectangle rect, int x) =>
        25 + (int)Math.Round(475 * Math.Clamp((x - rect.Left - 12.0) / (rect.Width - 24), 0, 1));

    public static void Activate(ProfileControl control, int x, Action<string, int> send)
    {
        if (!control.Enabled) return;
        var value = control.Key switch
        {
            "depth" => control.Value == 0 ? 8 : 10,
            "slider" => Slider(control.Bounds, x),
            _ => control.Value
        };
        send(control.Key, value);
    }

    public static Bitmap Render(ProfileView v, Point pointer)
    {
        var bitmap = new Bitmap(W, H);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.FromArgb(15, 24, 35));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var title = new Font("Segoe UI", 32, FontStyle.Bold, GraphicsUnit.Pixel);
        using var body = new Font("Segoe UI", 23, FontStyle.Regular, GraphicsUnit.Pixel);
        using var small = new Font("Segoe UI", 20, FontStyle.Regular, GraphicsUnit.Pixel);
        using var normal = new SolidBrush(Color.FromArgb(42, 60, 80));
        using var muted = new SolidBrush(Color.FromArgb(159, 181, 202));
        using var active = new SolidBrush(Color.FromArgb(81, 219, 208));
        using var hot = new SolidBrush(Color.FromArgb(69, 99, 128));
        using var warning = new SolidBrush(Color.FromArgb(255, 207, 131));
        using var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var clipped = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.LineLimit };
        var p = v.Profile;
        var av1 = v.Selected == StreamCodec.Av1;
        g.DrawString("Codec Swapper", title, Brushes.White, 34, 23);
        var state = v.Blocked ? "Check recovery" : "Selected  " + Name(v.Active);
        g.DrawString(state, body, active, 354, 31);
        g.DrawString(v.DriverCap is int cap ? $"Limit {cap:N0} Mbps" : "Limit unknown", small, muted, 593, 34);
        g.FillRectangle(normal, 38, 75, 984, 2);
        g.FillRectangle(normal, 38, 335, 984, 2);
        void Label(int y, string label, int x = 36) => g.DrawString(label, body, Brushes.White, x, y + 8);
        if (v.Display is { } display)
        {
            Label(94, "Sharpening"); Label(154, "Strength");
            Label(154, display.Strength.HasValue ? $"{display.Strength}%" : "—", 367);
            Label(214, "Advanced graphs"); Label(274, "Network QoS");
            Label(350, "Wrist HUD"); Label(410, "Controller"); Label(470, "Show on start"); Label(530, "Stream log");
        }
        else
        {
            Label(94, "Video codec"); Label(154, "Bitrate");
            Label(214, p.Automatic ? "Automatic" : $"{p.ManualMbps} Mbps");
            Label(274, v.LinksAllowed is bool links ? (links ? "Multi-link · on" : "Multi-link · off") : "Multi-link"); Label(350, "Rate control"); Label(410, "NVENC preset");
            Label(470, "VBV buffer"); Label(470, p.VbvFrames == 1 ? "1 frame" : $"{p.VbvFrames} frames", 351); Label(470, "Multipass", 565);
            if (av1) { Label(530, "AV1 output"); Label(530, "GOP", 565); }
            else
            {
                Label(530, "Stream width");
                if (v.Width > 0 && v.Selected == v.Active) Label(530, v.PendingWidth == 0 ? "Auto" : $"{v.PendingWidth ?? v.Width} px", 351);
                else Label(530, "Use Steam Link or switch codec first", Left);
            }
        }
        foreach (var c in Controls(v))
        {
            var r = c.Bounds;
            if (c.Key == "slider")
            {
                if (p.Automatic)
                {
                    g.DrawString($"Steam Link adapts  ·  manual value saved at {p.ManualMbps} Mbps", small, muted, r, centered);
                    continue;
                }
                int pixels = (int)Math.Round((r.Width - 24) * (p.ManualMbps - 25) / 475.0);
                g.FillRectangle(normal, r.X + 12, r.Y + 20, r.Width - 24, 8);
                g.FillRectangle(active, r.X + 12, r.Y + 20, pixels, 8);
                g.FillEllipse(active, r.X + pixels, r.Y + 12, 24, 24);
                continue;
            }
            var fill = !c.Enabled ? normal : c.Active ? active : r.Contains(pointer) ? hot : normal;
            g.FillRectangle(fill, r);
            if (c.Enabled && r.Contains(pointer)) g.DrawRectangle(Pens.White, r);
            g.DrawString(c.Text, body, !c.Enabled ? muted : c.Active ? Brushes.Black : Brushes.White, r, centered);
        }
        var info = av1 ? $"AV1 Main · 8-bit input · 90 Hz · 1024 × 4096 · limit {p.Av1Budget} Mbps"
            : v.Selected == StreamCodec.H264 ? "H.264 · 500 Mbps encoder ceiling · up to 1024 px per region"
            : "HEVC · Steam Link manages the connection. Encoder options require the Codec Swapper driver.";
        if (av1 && !v.Av1Available) info = "AV1 requires the stock 7.2 package. HEVC and H.264 remain available.";
        g.DrawString(v.Display?.Output ?? info, small, muted, 36, 598);
        var explanation = v.FullRestart ? "Restarting SteamVR can close a game. AV1 needs paired SSH and a password on the PC."
            : v.Restart ? "The headset may briefly disconnect while streaming restarts." : "Steam Link chooses the active links. Manual range is 25–500 Mbps.";
        if (v.Display != null) explanation = "Changes here apply immediately. Start SteamVR to read the current Steam Link settings.";
        if (v.Blocked && v.CanCheckFrame)
            explanation = "Wake the paired Frame. Checking it will not restart SteamVR or change the headset.";
        g.DrawString(explanation, small, v.Display == null && v.Restart ? warning : muted, 36, 634);
        g.DrawString(v.Notice, small, warning, new RectangleF(36, 669, 984, 86), clipped);
        return bitmap;
    }
}

internal sealed class ProfileWindow : Form
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 120 };
    private readonly TabControl _pages = new() { Dock = DockStyle.Fill };
    public void ShowSetupPage() => _pages.SelectedIndex = 1;
    public void ShowStreamPage() => _pages.SelectedIndex = 0;

    public ProfileWindow(Func<ProfileView> read, Action<string, int> send, MenuStrip menu, TabPage setup, Func<string> notice)
    {
        Text = "Codec Swapper";
        DoubleBuffered = true;
        StartPosition = FormStartPosition.CenterScreen;
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1200, 900);
        float scale = Math.Min(1f, Math.Min((area.Height - 145f) / ProfilePanel.H, (area.Width - 40f) / ProfilePanel.W));
        ClientSize = new Size((int)(ProfilePanel.W * scale), (int)(ProfilePanel.H * scale));
        MinimumSize = new Size(660, 540);
        var surface = new ProfileSurface { Dock = DockStyle.Fill, BackColor = Color.FromArgb(15, 24, 35) };
        var footer = new StatusStrip { SizingGrip = true, ShowItemToolTips = true };
        var status = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        footer.Items.Add(status);
        menu.Dock = DockStyle.Top;
        var stream = new TabPage("Stream settings") { BackColor = surface.BackColor };
        stream.Controls.Add(surface);
        _pages.TabPages.Add(stream);
        _pages.TabPages.Add(setup);
        Controls.Add(_pages);
        Controls.Add(footer);
        Controls.Add(menu);
        MainMenuStrip = menu;
        Point pointer = new(-1, -1);
        ProfileControl? pressed = null;
        Rectangle Canvas()
        {
            var fit = Math.Min(surface.ClientSize.Width / (float)ProfilePanel.W, surface.ClientSize.Height / (float)ProfilePanel.H);
            var w = Math.Max(1, (int)(ProfilePanel.W * fit));
            var h = Math.Max(1, (int)(ProfilePanel.H * fit));
            return new Rectangle((surface.ClientSize.Width - w) / 2, (surface.ClientSize.Height - h) / 2, w, h);
        }
        Point Local(Point point)
        {
            var rect = Canvas();
            return new((point.X - rect.X) * ProfilePanel.W / rect.Width, (point.Y - rect.Y) * ProfilePanel.H / rect.Height);
        }
        ProfileView? last = null;
        surface.Paint += (_, e) =>
        {
            using var frame = ProfilePanel.Render(last = read(), pointer);
            e.Graphics.DrawImage(frame, Canvas());
        };
        surface.MouseMove += (_, e) =>
        {
            pointer = Local(e.Location);
            if (pressed is { Key: "slider" }) ProfilePanel.Activate(pressed, pointer.X, send);
            surface.Invalidate();
        };
        surface.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                pressed = ProfilePanel.Controls(read()).Find(c => c.Enabled && c.Bounds.Contains(Local(e.Location)));
                surface.Capture = pressed != null;
            }
        };
        surface.MouseUp += (_, e) =>
        {
            var at = Local(e.Location);
            if (pressed != null && (pressed.Key == "slider" || pressed.Bounds.Contains(at)))
                ProfilePanel.Activate(pressed, at.X, send);
            pressed = null;
            surface.Capture = false;
        };
        surface.MouseCaptureChanged += (_, _) => { if (!surface.Capture) pressed = null; };
        // Let menu items retain ordinary keyboard navigation.
        surface.TabStop = true;
        surface.MouseDown += (_, _) => surface.Focus();
        surface.PreviewKeyDown += (_, e) => { if (e.KeyCode is Keys.Left or Keys.Right) e.IsInputKey = true; };
        surface.KeyDown += (_, e) =>
        {
            if (e.KeyCode is Keys.Left or Keys.Right) send("step", e.KeyCode == Keys.Left ? -1 : 1);
        };
        _timer.Tick += (_, _) =>
        {
            if (surface.Visible && last != read()) surface.Invalidate();
            var message = notice();
            if (status.Text != message) { status.Text = message; status.ToolTipText = message; }
        };
        surface.Resize += (_, _) => surface.Invalidate();
        VisibleChanged += (_, _) => _timer.Enabled = Visible;
        _timer.Start();
    }
    private sealed class ProfileSurface : Panel
    {
        public ProfileSurface() { SetStyle(ControlStyles.Selectable, true); DoubleBuffered = true; ResizeRedraw = true; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
