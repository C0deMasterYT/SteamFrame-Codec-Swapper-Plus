using CodecSwapper;

namespace CodecSwapperTests;

public sealed class MenuSliderTests
{
    [Fact]
    public void Every_manual_bitrate_is_available()
    {
        for (var value = 25; value <= 500; ++value) Assert.Equal(value, MenuBitrateSlider.Snapped(value));
        Assert.Equal(25, MenuBitrateSlider.Snapped(0));
        Assert.Equal(500, MenuBitrateSlider.Snapped(501));
    }
}
