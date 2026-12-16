using AndroidCamera.Core;

namespace AndroidCamera.ViewModels.Tests;

public class AutoFramingViewModelTests
{
    [Fact]
    public async Task EditsApplyLiveAndOnlyAutoFramingIsWritten()
    {
        await using var h = new Harness();
        using var picture = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        using var vm = new AutoFramingViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        Assert.False(vm.IsOn);
        Assert.False(vm.HasStatus);
        picture.Zoom = 150;
        vm.IsOn = true;
        vm.Tightness = 90;
        vm.Speed = 10;
        vm.MaxZoom = 247; // snapped to the slider's steps
        await Harness.Eventually(() => h.Camera.Current is { AutoFraming: true, FramingTightness: 90, FramingSpeed: 10, FramingMaxZoom: 250, Zoom: 150 },
            "both applied");
        Assert.Equal("Close", vm.TightnessText);
        Assert.Equal("Smooth", vm.SpeedText);
        Assert.Equal("2.50×", vm.MaxZoomText);
        Assert.True(vm.HasStatus);
    }

    [Fact]
    public async Task TheZoomNoteExplainsHowItCombinesWithDigitalZoom()
    {
        await using var h = new Harness();
        using var vm = new AutoFramingViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        Assert.Equal("Works on top of Digital zoom in Picture. Up to 2.00× in total.", vm.ZoomNote);
        h.Session.Begin(); // the monitor pushes changes made elsewhere
        await h.Camera.UpdateAsync(p => p with { Zoom = 150 });
        await Harness.Eventually(() => vm.ZoomNote.Contains("(1.50×)"), "the note follows the manual zoom");
        Assert.Equal("Works on top of Digital zoom in Picture (1.50×): up to 3.00× in total.", vm.ZoomNote);
    }

    [Fact]
    public async Task OutOfRangeValuesAreClamped()
    {
        await using var h = new Harness();
        using var vm = new AutoFramingViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        vm.Tightness = 400;
        vm.Speed = -5;
        vm.MaxZoom = 50;
        await Harness.Eventually(() => h.Camera.Current is { FramingTightness: 100, FramingSpeed: 0, FramingMaxZoom: 120 }, "clamped");
        Assert.Equal("Close", vm.TightnessText);
        Assert.Equal("1.20×", vm.MaxZoomText);
    }
}
