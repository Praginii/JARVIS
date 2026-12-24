using Jarvis.Hands;

namespace Jarvis.Tests;

public class HandsTests
{
    [Theory]
    [InlineData("Control+W", "ctrl+w")]
    [InlineData("control+alt+y", "ctrl+alt+y")]
    [InlineData("Escape", "esc")]
    [InlineData("ctrl+Return", "ctrl+enter")]
    [InlineData("shift+del", "shift+delete")]
    [InlineData("page up", "pageup")]
    [InlineData("ctrl+s", "ctrl+s")]
    public void Shortcuts_have_one_spelling(string said, string meant) => Assert.Equal(meant, HandsService.Shortcut(said));

    [Fact] public void Tab_and_enter_are_kept_and_sent_alone() => Assert.Equal(["a", "\t", "b", "\n", "c"], HandsService.Strokes("a\tb\r\nc"));

    [Fact] public void Long_text_is_typed_in_pieces() => Assert.Equal([new string('x', 24), "x"], HandsService.Strokes(new string('x', 25)));

    [Fact] public void Points_stay_on_the_primary_screen()
    {
        Assert.Equal((0, 0), HandsService.ScreenPoint(0, 0, 1920, 1080));
        Assert.Equal((1919, 1079), HandsService.ScreenPoint(1000, 1000, 1920, 1080));
    }

    [Fact] public void Takeover_distinguishes_real_human_input_from_injected_events()
    {
        Assert.True(Takeover.IsHumanKey(0x00));
        Assert.False(Takeover.IsHumanKey(0x10)); // LLKHF_INJECTED
        Assert.True(Takeover.IsHumanMouse(0x00));
        Assert.False(Takeover.IsHumanMouse(0x01)); // LLMHF_INJECTED
    }
}
