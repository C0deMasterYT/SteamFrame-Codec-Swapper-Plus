namespace CodecSwapper;

/// <summary>SteamVR owns the tab's visibility, pointer and placement. The tray owns all edits.</summary>
public sealed class StreamDashboard(OpenVrOverlayApi api, Action<string, int> send, Action<string> log)
{
    public ProfileView? View { get; set; }
    public bool OpenRequested { get; set; }
    public bool ReviewRequested { get; set; }
    private ulong _main, _thumbnail;
    private ProfileView? _rendered;
    private Point _pointer = new(-1, -1);
    private ProfileControl? _pressed, _hover;
    private long _retryAfter;
    private bool _redraw;

    public void Tick()
    {
        if (View is not { } view || !api.Connected) return;
        if (ReviewRequested)
        {
            ReviewRequested = false;
            if (_main != 0 && api.DashboardVisible()) OpenRequested = true;
            else send("desktop-review", 0);
        }
        if (_main == 0)
        {
            if (Environment.TickCount64 < _retryAfter) return;
            _retryAfter = Environment.TickCount64 + 5000;
            (_main, _thumbnail) = api.CreateSettingsTab();
            if (_main == 0) { log("SteamVR declined the Codec Swapper dashboard tab."); return; }
            api.SetWidth(_main, 2.0f);
            api.EnableLaser(_main, ProfilePanel.W, ProfilePanel.H);
            using var icon = new Bitmap(128, 128);
            using (var g = Graphics.FromImage(icon))
            {
                g.Clear(Color.FromArgb(15, 24, 35));
                using var pen = new Pen(Color.Turquoise, 10);
                foreach (var (y, x) in new[] { (34, 45), (64, 81), (94, 56) })
                {
                    g.DrawLine(pen, 18, y, 110, y);
                    g.FillEllipse(Brushes.White, x - 12, y - 12, 24, 24);
                }
            }
            api.SetImage(_thumbnail, HudPanel.ToRgba(icon), 128, 128);
            _redraw = true;
        }
        if (OpenRequested) { api.ShowSettingsTab(); OpenRequested = false; }
        var active = api.DashboardVisible() && api.IsSettingsTabActive(_main);
        if (!active) { _pressed = _hover = null; _pointer = new(-1, -1); }
        foreach (var e in api.PollEvents(_main))
        {
            if (!active) continue;
            if (e.Kind == OverlayEventKind.FocusLeave) { _pressed = _hover = null; _pointer = new(-1, -1); _redraw = true; continue; }
            if (e.Kind is not (OverlayEventKind.MouseDown or OverlayEventKind.MouseUp or OverlayEventKind.MouseMove)) continue;
            _pointer = new((int)e.X, ProfilePanel.H - 1 - (int)e.Y);
            var hit = ProfilePanel.Controls(view).Find(c => c.Bounds.Contains(_pointer));
            if (_hover != hit) { _hover = hit; _redraw = true; }
            if (e.Kind == OverlayEventKind.MouseDown) _pressed = hit;
            if (_pressed is { Key: "slider" } slider && e.Kind == OverlayEventKind.MouseMove)
                ProfilePanel.Activate(slider, _pointer.X, send);
            if (e.Kind == OverlayEventKind.MouseUp)
            {
                if (_pressed != null && (_pressed == hit || _pressed.Key == "slider"))
                    ProfilePanel.Activate(_pressed, _pointer.X, send);
                _pressed = null;
            }
        }
        if (_rendered != null && (!active || (!_redraw && view == _rendered))) return;
        using var image = ProfilePanel.Render(view, _pointer);
        api.SetImage(_main, HudPanel.ToRgba(image), ProfilePanel.W, ProfilePanel.H);
        _rendered = view;
        _redraw = false;
    }

    public void Close()
    {
        if (api.Connected && _main != 0) api.DestroyOverlay(_main);
        if (api.Connected && _thumbnail != 0) api.DestroyOverlay(_thumbnail);
        _main = _thumbnail = 0;
        ReviewRequested = OpenRequested = false;
        _pressed = _hover = null;
        _rendered = null;
        _retryAfter = 0;
    }
}
