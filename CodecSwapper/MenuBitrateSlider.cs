namespace CodecSwapper;

/// <summary>One Mbps steps, with the live value shown while dragging. Apply only on release.</summary>
public sealed class MenuBitrateSlider : ToolStripControlHost
{
    public const int Minimum = TrayController.MinimumMbps, Maximum = TrayController.MaximumMbps, Snap = 50, MenuWidth = 300;
    private readonly TrackBar _slider;
    private readonly ToolStripLabel _label;
    private bool _syncing, _dragging;
    private DateTime _holdUntil;

    public MenuBitrateSlider(ToolStripLabel label, Func<int, Task> apply) : base(new TrackBar
    {
        Minimum = Minimum, Maximum = Maximum, TickFrequency = Snap, SmallChange = 1, LargeChange = 10,
        AutoSize = false, Size = new Size(MenuWidth - 12, 40), TickStyle = TickStyle.BottomRight,
    })
    {
        _label = label;
        _slider = (TrackBar)Control;
        AutoSize = false; Size = new Size(MenuWidth, 44); Padding = new Padding(6, 0, 6, 0);
        _slider.ValueChanged += (_, _) =>
        {
            if (_syncing) return;
            _label.Text = Caption(_slider.Value);
        };
        _slider.MouseDown += (_, _) => _dragging = true;
        _slider.MouseUp += async (_, _) => { _dragging = false; _holdUntil = DateTime.UtcNow.AddSeconds(3); await apply(_slider.Value); };
        _slider.KeyUp += async (_, _) => { _holdUntil = DateTime.UtcNow.AddSeconds(3); await apply(_slider.Value); };
    }

    public static int Snapped(int mbps) => Math.Clamp(mbps, Minimum, Maximum);

    private static string Caption(int mbps) => $"Bitrate: {mbps} Mbps";

    /// <summary>Shows the controller's value, unless the user is moving the slider or has just let go of it.</summary>
    public void SetValue(int mbps)
    {
        if (_dragging || DateTime.UtcNow < _holdUntil) return;
        _label.Text = Caption(mbps);
        if (_slider.Focused && _slider.Value == mbps) return;
        _syncing = true;
        try { _slider.Value = Math.Clamp(mbps, Minimum, Maximum); } finally { _syncing = false; }
    }
}
