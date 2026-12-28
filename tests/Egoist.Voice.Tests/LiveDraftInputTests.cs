using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class LiveDraftInputTests
{
    [Fact]
    public void A_completed_click_is_not_an_extra_unmatched_action_at_the_next_poll()
    {
        uint tick = 1;
        using var pointer = new FieldFocusWatch(0, 0, () => tick);
        pointer.NoteAction();
        pointer.NoteLeftRelease(2, 2, tick = 3);
        var version = pointer.ActionVersion;
        pointer.CheckHeldInput();
        Assert.Equal(version, pointer.ActionVersion);
        pointer.NoteAction(FieldInputAction.Keyboard);
        Assert.Equal(version + 1, pointer.ActionVersion);
    }

    private static void DraftKey(FieldFocusWatch watch, uint time, bool down) =>
        Assert.False(CancelKeyWatcher.ObserveInput(watch, 0xE7, down, time,
            TextInsertionService.InjectionSignature, 0x1B, inline: true));

    [Theory]
    [InlineData(100u, 500u)]
    [InlineData(500u, 500u)]
    [InlineData(uint.MaxValue - 2, uint.MaxValue - 2)]
    public void Lagging_input_during_the_first_word_keeps_the_mouse_take_alive(uint sample, uint first)
    {
        var press = first - 400;
        var tick = press - 24;
        using var pointer = new FieldFocusWatch(0, 0, () => tick, click: new PressClick(8, 7, tick - 1, press));
        var take = new TakeContext(1, 1, 123, CancellationToken.None) { QueueFocus = pointer };
        try
        {
            pointer.NoteTrigger(tick = press);
            pointer.CheckHeldInput();
            tick = sample;
            for (uint i = 0; i < 6; i++)
            {
                DraftKey(pointer, unchecked(first + i), down: true);
                DraftKey(pointer, unchecked(first + i), down: false);
            }
            pointer.CheckHeldInput();
            Assert.True(take.OriginUninterrupted);
            Assert.Equal(0, pointer.ActionVersion);
            Assert.False(pointer.IsMovement(sample));
            pointer.NoteMovement(tick = unchecked(first + 7));
            pointer.CheckHeldInput();
            DraftKey(pointer, tick = unchecked(first + 100), down: true);
            pointer.CheckHeldInput();
            Assert.True(take.OriginUninterrupted);
        }
        finally { take.Dispose(); }
    }

    [Theory]
    [InlineData(501u)]
    [InlineData(466u)]
    public void Gap_or_expired_signed_tick_is_not_a_draft(uint sample)
    {
        uint tick = 42;
        using var pointer = new FieldFocusWatch(0, 0, () => tick);
        DraftKey(pointer, 466, down: true);
        DraftKey(pointer, 500, down: false);
        DraftKey(pointer, 502, down: true);
        tick = sample;
        pointer.CheckHeldInput();
        Assert.Equal(FieldInputAction.UnmatchedInput, pointer.FirstAction);
    }

    [Theory]
    [InlineData(0x09)]
    [InlineData(0x41)]
    [InlineData(0xE7)]
    [InlineData(0)]
    public void A_click_or_unsigned_key_still_interrupts_a_signed_burst(int key)
    {
        uint tick = 42;
        using var pointer = new FieldFocusWatch(0, 0, () => tick);
        DraftKey(pointer, ++tick, down: true);
        if (key == 0) pointer.NoteAction();
        else Assert.False(CancelKeyWatcher.ObserveInput(pointer, key, true, tick, 0, 0x1B, inline: true));
        DraftKey(pointer, tick, down: false);
        pointer.NoteMovement(tick);
        pointer.CheckHeldInput();
        Assert.Equal(key == 0 ? FieldInputAction.Button : FieldInputAction.Keyboard, pointer.FirstAction);
    }
}
