using Egoist.Voice.Services;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Egoist.Voice.Tests;

public sealed class MouseActivationTests
{
    [Fact]
    public void Real_callback_emits_one_press_and_waits_for_the_last_selected_release()
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MousePushToTalkService);
        // Прямой вызов колбэка с синтетической структурой не устанавливает глобальный хук.
        var service = (MousePushToTalkService)RuntimeHelpers.GetUninitializedObject(type);
        type.GetField("_buttons", members)!.SetValue(service,
            MouseActivationButtons.Middle | MouseActivationButtons.Mouse4 | MouseActivationButtons.Mouse5);
        var held = new MouseButtonHoldState();
        var debounce = new ButtonDebounce();
        type.GetField("_heldButtons", members)!.SetValue(service, held);
        type.GetField("_debounce", members)!.SetValue(service, debounce);
        type.GetField("_trace", members)!.SetValue(service, new PushToTalkEventTrace());
        var presses = 0;
        var releases = 0;
        service.Pressed += (_, _) => presses++;
        service.Released += (_, _) => releases++;
        var inputType = type.GetNestedType("MsllHookStruct", BindingFlags.NonPublic)!;
        var input = Marshal.AllocHGlobal(Marshal.SizeOf(inputType));
        try
        {
            Assert.Equal((nint)1, Send(0x020B, 1));
            Assert.Equal((nint)1, Send(0x0207, 0));
            Assert.Equal((nint)1, Send(0x020B, 2));
            Assert.Equal(1, presses);
            Assert.Equal((nint)1, Send(0x020C, 1));
            Assert.Equal((nint)1, Send(0x0208, 0));
            Assert.False(debounce.ReleasePending);
            Assert.Equal(0, releases);
            Assert.Equal((nint)1, Send(0x020C, 2));
            Assert.True(debounce.ReleasePending);
            Thread.Sleep(debounce.ReleaseWindowMs + 30);
            type.GetMethod("OnReleaseTimer", members)!.Invoke(service, null);
            Assert.Equal(1, releases);
            Assert.False(held.Any);
        }
        finally
        {
            type.GetMethod("CancelReleaseTimer", members)!.Invoke(service, null);
            Marshal.FreeHGlobal(input);
        }

        nint Send(int message, uint button)
        {
            Marshal.StructureToPtr(Activator.CreateInstance(inputType)!, input, false);
            Marshal.WriteInt32(input, (int)Marshal.OffsetOf(inputType, "MouseData"), (int)(button << 16));
            Marshal.WriteInt32(input, (int)Marshal.OffsetOf(inputType, "Time"), Environment.TickCount);
            return (nint)type.GetMethod("HookCallbackCore", members)!.Invoke(service, [0, (nint)message, input])!;
        }
    }

    [Fact]
    public void Releasing_one_of_several_buttons_keeps_dictation_held()
    {
        var held = new MouseButtonHoldState();
        held.Press(MouseActivationButtons.Mouse4);
        held.Press(MouseActivationButtons.Middle);
        held.Press(MouseActivationButtons.Mouse5);

        Assert.Equal(MouseButtonRelease.StillHeld, held.Release(MouseActivationButtons.Middle));
        Assert.Equal(MouseButtonRelease.StillHeld, held.Release(MouseActivationButtons.Mouse4));
        Assert.True(held.Any);
        Assert.Equal(MouseButtonRelease.Last, held.Release(MouseActivationButtons.Mouse5));
        Assert.False(held.Any);
        Assert.Equal(MouseButtonRelease.Ignored, held.Release(MouseActivationButtons.Mouse5));
    }

    [Fact]
    public void Repeated_down_is_balanced_by_one_release_and_unmatched_up_is_ignored()
    {
        var held = new MouseButtonHoldState();
        held.Press(MouseActivationButtons.Mouse4);
        held.Press(MouseActivationButtons.Mouse4);
        Assert.Equal(MouseButtonRelease.Ignored, held.Release(MouseActivationButtons.Mouse5));
        Assert.True(held.Any);
        Assert.Equal(MouseButtonRelease.Last, held.Release(MouseActivationButtons.Mouse4));
        held.Press(MouseActivationButtons.Middle);
        held.Reset();
        Assert.Equal(MouseButtonRelease.Ignored, held.Release(MouseActivationButtons.Middle));
        Assert.False(held.Any);
    }

    [Theory]
    [InlineData(0x0207, 0u, MouseActivationButtons.Middle)]
    [InlineData(0x0208, 0u, MouseActivationButtons.Middle)]
    [InlineData(0x020B, 0x0001_0000u, MouseActivationButtons.Mouse4)]
    [InlineData(0x020C, 0x0002_0000u, MouseActivationButtons.Mouse5)]
    [InlineData(0x020B, 0x0006_0000u, MouseActivationButtons.None)]
    [InlineData(0x0201, 0u, MouseActivationButtons.None)]
    public void Only_supported_mouse_messages_are_decoded(int message, uint data, MouseActivationButtons expected) =>
        Assert.Equal(expected, MousePushToTalkService.DecodeButton(message, data));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Multiple_mouse_buttons_round_trip_with_optional_custom_keyboard(bool keyboardEnabled)
    {
        var root = Path.Combine(Path.GetTempPath(), "egoist-voice-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var shortcut = keyboardEnabled ? new KeyboardShortcut(HotkeyModifiers.Alt, 0x20) : (KeyboardShortcut?)null;
            var expected = new ActivationConfiguration(ActivationBinding.CustomMouse, shortcut,
                MouseActivationButtons.Middle | MouseActivationButtons.Mouse4 | MouseActivationButtons.Mouse5);
            var service = new ActivationSettingsService(Path.Combine(root, "activation.json"));
            service.Save(expected);
            var actual = service.Load();

            Assert.Equal(expected, actual);
            Assert.Equal(shortcut, ActivationBindingInfo.Keyboard(actual));
            Assert.Equal(expected.MouseButtons, ActivationBindingInfo.MouseButtons(actual));
            Assert.Contains("Mouse 3 / Mouse 4 / Mouse 5", ActivationBindingInfo.DisplayName(actual));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(9)]
    public void Invalid_mouse_selection_does_not_replace_saved_binding(int invalidButtons)
    {
        var root = Path.Combine(Path.GetTempPath(), "egoist-voice-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var service = new ActivationSettingsService(Path.Combine(root, "activation.json"));
            service.Save(ActivationConfiguration.Default);
            Assert.Throws<InvalidDataException>(() => service.Save(
                new ActivationConfiguration(ActivationBinding.CustomMouse, null, (MouseActivationButtons)invalidButtons)));
            Assert.Equal(ActivationConfiguration.Default, service.Load());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
