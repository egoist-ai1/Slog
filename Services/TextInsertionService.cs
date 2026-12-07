using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Egoist.Voice.Services;

public sealed class TextInsertionService : ITextInsertionService
{
    private const uint InputKeyboard = 1;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;
    private const uint KeyEventScanCode = 0x0008;
    private const uint KeyEventExtendedKey = 0x0001;
    private const ushort VkNoName = 0xFC;
    private const uint MapVkToVsc = 0;
    private const ushort VkControl = 0x11;
    private const ushort VkShift = 0x10;
    private const ushort VkMenu = 0x12;
    private const ushort VkLwin = 0x5B;
    private const ushort VkRwin = 0x5C;
    private const ushort VkV = 0x56;
    private const ushort VkInsert = 0x2D;
    private static readonly (ushort Key, HotkeyModifiers Modifier)[] PhysicalModifiers =
    [
        (0xA2, HotkeyModifiers.Control), (0xA3, HotkeyModifiers.Control),
        (0xA0, HotkeyModifiers.Shift), (0xA1, HotkeyModifiers.Shift),
        (0xA4, HotkeyModifiers.Alt), (0xA5, HotkeyModifiers.Alt),
        (VkLwin, HotkeyModifiers.Windows), (VkRwin, HotkeyModifiers.Windows)
    ];

    /// <summary>
    /// Stamped into every synthetic event so applications with their own input hooks — and our own
    /// diagnostics — can tell our injection apart from a real keystroke.
    /// </summary>
    internal const uint InjectionSignature = 0x45474F49;

    /// <summary>Overrides automatic target detection. Null means "decide from the foreground window".</summary>
    public PasteMethod? ForcedMethod { get; set; }

    internal static int NativeInputSize => Marshal.SizeOf<Input>();

    /// <summary>Number of synthetic events a paste method emits. Exposed for tests.</summary>
    internal static int PasteEventCount(PasteMethod method) => BuildPasteInputs(method).Length;

    internal static bool CanSendLiveText(HotkeyModifiers allowedModifiers)
    {
        Span<ushort> held = stackalloc ushort[8];
        return ReadLiveModifiers(allowedModifiers, held, out _) >= 0;
    }

    private static bool IsHeld(ushort key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private static int ReadLiveModifiers(HotkeyModifiers allowed, Span<ushort> held, out bool suppressMenu)
    {
        var count = 0;
        suppressMenu = false;
        foreach (var (key, modifier) in PhysicalModifiers)
        {
            if (!IsHeld(key)) continue;
            if ((allowed & modifier) == 0) return -1;
            held[count++] = key;
            suppressMenu |= modifier is HotkeyModifiers.Alt or HotkeyModifiers.Windows;
        }
        return count;
    }

    internal static bool TrySendLiveText(string text, nint originalWindow, CancellationToken cancellationToken,
        Func<bool> tryBeginWrite, HotkeyModifiers allowedModifiers)
    {
        const ushort vkBackspace = 0x08;
        if (cancellationToken.IsCancellationRequested || text.Length > 8192 || text.Any(char.IsControl))
            return false;

        Span<ushort> held = stackalloc ushort[8];
        var heldCount = ReadLiveModifiers(allowedModifiers, held, out var suppressMenu);
        if (heldCount < 0) return false;
        var inputs = new Input[2 * Math.Max(text.Length, 1) + 2 * heldCount + (suppressMenu ? 2 : 0)];
        var next = 0;
        if (suppressMenu)
        {
            inputs[next++] = CreateKeyboardInput(VkNoName, 0);
            inputs[next++] = CreateKeyboardInput(VkNoName, KeyEventKeyUp);
        }
        for (var i = heldCount - 1; i >= 0; i--)
            inputs[next++] = CreateKeyboardInput(held[i], KeyEventKeyUp);

        if (text.Length == 0)
        {
            inputs[next++] = CreateKeyboardInput(vkBackspace, 0);
            inputs[next++] = CreateKeyboardInput(vkBackspace, KeyEventKeyUp);
        }
        for (var index = 0; index < text.Length; index++)
        {
            inputs[next] = new Input
            {
                Type = InputKeyboard,
                Union = new InputUnion
                {
                    Keyboard = new KeyboardInput
                    {
                        ScanCode = text[index],
                        Flags = KeyEventUnicode,
                        ExtraInfo = InjectionSignature
                    }
                }
            };
            inputs[next + 1] = inputs[next];
            inputs[next + 1].Union.Keyboard.Flags |= KeyEventKeyUp;
            next += 2;
        }

        for (var i = 0; i < heldCount; i++)
            inputs[next++] = CreateKeyboardInput(held[i], 0);

        Span<ushort> current = stackalloc ushort[8];
        if (cancellationToken.IsCancellationRequested || NativeMethods.GetForegroundWindow() != originalWindow ||
            ReadLiveModifiers(allowedModifiers, current, out _) != heldCount ||
            !current[..heldCount].SequenceEqual(held[..heldCount]) || !tryBeginWrite()) return false;

        // Windows обрабатывает пакет последовательно. Удерживаемая клавиша диктовки остаётся зажатой.
        return SendInput((uint)inputs.Length, inputs, NativeInputSize) == inputs.Length;
    }

    public async Task InsertAsync(string text, nint targetWindow, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var foreground = NativeMethods.GetForegroundWindow();
        AppLog.Write($"Text insertion requested: characters={text.Length}, target=0x{targetWindow:X}, foreground=0x{foreground:X}");
        if (targetWindow != 0 && foreground != targetWindow)
        {
            if (!IsWindow(targetWindow) || IsIconic(targetWindow))
            {
                throw new InvalidOperationException(
                    "Исходное поле больше не активно. Текст скопирован: нажмите Ctrl+V.");
            }
            var restored = NativeMethods.SetForegroundWindow(targetWindow);
            AppLog.Write($"Foreground restore requested: success={restored}");

            // Polled instead of a flat 80 ms sleep. The switch usually completes in one or two
            // ticks, and paying the worst case on every dictation is 70 ms of pure waiting.
            if (!await WaitForForegroundAsync(targetWindow, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "Исходное поле больше не активно. Текст скопирован: нажмите Ctrl+V.");
            }
        }

        var effectiveTarget = targetWindow != 0 ? targetWindow : NativeMethods.GetForegroundWindow();
        if (effectiveTarget != 0 && IsHigherIntegrityTarget(effectiveTarget))
        {
            AppLog.Write($"Target window has higher integrity (UIPI): target=0x{effectiveTarget:X}");
            throw new InvalidOperationException(DescribeInjectionFailure(effectiveTarget));
        }

        var method = ForcedMethod ?? PasteTargetPolicy.ResolveForWindow(effectiveTarget).Method;
        if (method == PasteMethod.ClipboardOnly)
        {
            throw new InvalidOperationException("Текст скопирован: нажмите Ctrl+V.");
        }

        var targetLayout = ResolveKeyboardLayout(effectiveTarget);

        // Sanitation and the paste chord go out as one SendInput block. As two calls, real user
        // input could interleave between them and land inside the chord.
        var inputs = BuildModifierRelease(method, targetLayout).Concat(BuildPasteInputs(method, targetLayout)).ToArray();
        var sent = SendInput((uint)inputs.Length, inputs, NativeInputSize);
        if (sent != inputs.Length)
        {
            var error = Marshal.GetLastWin32Error();
            AppLog.Write($"SendInput incomplete: sent={sent}, expected={inputs.Length}, error={error}");
            throw new Win32Exception(error, DescribeInjectionFailure(targetWindow));
        }
        AppLog.Write($"SendInput succeeded: events={sent}, method={method}");
    }

    /// <summary>
    /// Определяет, запущено ли целевое окно с более высокими правами (администратор / UIPI).
    /// Windows тихо отбрасывает SendInput в такие окна и возвращает успех, поэтому без проверки
    /// Слог показывал бы «Вставлено» и затирал буфер обмена раньше, чем пользователь нажмёт Ctrl+V.
    /// </summary>
    private static bool IsHigherIntegrityTarget(nint targetWindow)
    {
        if (GameForegroundPolicy.GetWindowThreadProcessId(targetWindow, out var processId) == 0 || processId == 0)
            return false;
        if (processId == (uint)Environment.ProcessId)
            return false;

        var self = CurrentProcessTokenInfo.Value;

        var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == 0)
        {
            // Отказ доступа на OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION) означает защищённый/повышенный процесс.
            return Marshal.GetLastWin32Error() == ErrorAccessDenied;
        }
        try
        {
            if (!OpenProcessToken(process, TokenQuery, out var token))
                return Marshal.GetLastWin32Error() == ErrorAccessDenied;
            try
            {
                var target = ReadTokenInfo(token);
                // Правило Windows UIPI: SendInput блокируется, если уровень целостности цели выше нашего
                // либо при равном уровне целостности у цели есть флаг uiAccess, а у нас его нет.
                if (self.IntegrityRid.HasValue && target.IntegrityRid.HasValue)
                {
                    if (target.IntegrityRid.Value > self.IntegrityRid.Value)
                        return true;
                    if (target.IntegrityRid.Value == self.IntegrityRid.Value && target.UiAccess && !self.UiAccess)
                        return true;
                    return false;
                }
                return !self.Elevated && (target.Elevated || (target.UiAccess && !self.UiAccess));
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private readonly record struct ProcessTokenInfo(bool Elevated, bool UiAccess, uint? IntegrityRid);

    private static readonly Lazy<ProcessTokenInfo> CurrentProcessTokenInfo = new(() =>
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
            return default;
        try { return ReadTokenInfo(token); }
        finally { CloseHandle(token); }
    });

    private static ProcessTokenInfo ReadTokenInfo(nint token)
    {
        var elevated = GetTokenInformation(token, TokenElevationClass, out var elev, sizeof(int), out _) && elev != 0;
        var uiAccess = GetTokenInformation(token, TokenUiAccessClass, out var uia, sizeof(int), out _) && uia != 0;
        var integrityRid = TryReadIntegrityRid(token);
        return new ProcessTokenInfo(elevated, uiAccess, integrityRid);
    }

    private static uint? TryReadIntegrityRid(nint token)
    {
        GetTokenInformation(token, TokenIntegrityLevelClass, nint.Zero, 0, out var needed);
        if (needed <= 0 || needed > 4096)
            return null;

        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!GetTokenInformation(token, TokenIntegrityLevelClass, buffer, needed, out _))
                return null;

            var sid = Marshal.ReadIntPtr(buffer, 0);
            if (sid == nint.Zero)
                return null;

            var countPtr = GetSidSubAuthorityCount(sid);
            if (countPtr == nint.Zero)
                return null;

            var count = Marshal.ReadByte(countPtr);
            if (count == 0)
                return null;

            var ridPtr = GetSidSubAuthority(sid, (uint)(count - 1));
            return ridPtr == nint.Zero ? null : unchecked((uint)Marshal.ReadInt32(ridPtr));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static nint ResolveKeyboardLayout(nint targetWindow)
    {
        if (targetWindow == 0) return 0;
        var threadId = GameForegroundPolicy.GetWindowThreadProcessId(targetWindow, out _);
        return threadId != 0 ? GetKeyboardLayout(threadId) : 0;
    }

    /// <summary>
    /// UIPI blocks injection into a process of higher integrity and reports nothing at all — neither
    /// a return value nor a last error. Guessing is the only option, so at least guess out loud
    /// instead of failing with a message that sends the user looking in the wrong place.
    /// </summary>
    private static string DescribeInjectionFailure(nint targetWindow)
    {
        var target = PasteTargetPolicy.ResolveForWindow(targetWindow);
        return target.ProcessName.Length > 0
            ? $"Windows не разрешила вставку в «{target.ProcessName}». Возможно, окно запущено от администратора — нажмите Ctrl+V."
            : "Windows не разрешила вставку в активное поле. Текст скопирован: нажмите Ctrl+V.";
    }

    /// <summary>
    /// Releases physical modifiers the user is still holding, which would otherwise turn Ctrl+V into
    /// Ctrl+Shift+V or leave Right Shift/Alt/AltGr stuck. Sends a no-op keystroke before releasing
    /// Alt or Win so the target window does not activate its menu bar or the Start menu.
    /// </summary>
    internal static List<Input> BuildModifierRelease(PasteMethod method, nint layout = 0)
    {
        var held = new List<ushort>(8);
        var suppressMenu = false;
        foreach (var (key, modifier) in PhysicalModifiers)
        {
            // Для Ctrl+V и Ctrl+Shift+V клавишу Ctrl отпускать не обязательно (мы нажмём её в хорде),
            // но для Shift+Insert зажатый Ctrl превратил бы вставку в Ctrl+Shift+Insert.
            if (modifier == HotkeyModifiers.Control && method != PasteMethod.ShiftInsert)
                continue;
            if (!IsHeld(key))
                continue;
            held.Add(key);
            if (modifier is HotkeyModifiers.Alt or HotkeyModifiers.Windows)
                suppressMenu = true;
        }

        var inputs = new List<Input>(held.Count + (suppressMenu ? 2 : 0));
        if (suppressMenu)
        {
            inputs.Add(CreateKeyboardInput(VkNoName, 0, layout));
            inputs.Add(CreateKeyboardInput(VkNoName, KeyEventKeyUp, layout));
        }

        foreach (var key in held)
        {
            inputs.Add(CreateKeyboardInput(key, KeyEventKeyUp, layout));
        }
        return inputs;
    }

    /// <summary>
    /// Keys that live on the extended part of the keyboard. With KEYEVENTF_SCANCODE Windows ignores
    /// the virtual key entirely and reads the scan code, and the extended flag is the only thing
    /// separating grey Insert (scan 0x52 + extended) from Numpad 0 (scan 0x52). Without it the
    /// Shift+Insert fallback typed a literal "0" into the terminal it was meant to rescue.
    /// </summary>
    private static bool IsExtendedKey(ushort virtualKey) => virtualKey is
        VkInsert or VkLwin or VkRwin or
        0x2E or // Delete
        0x24 or // Home
        0x23 or // End
        0x21 or // Page Up
        0x22 or // Page Down
        0x25 or 0x26 or 0x27 or 0x28 or // arrows
        0xA3 or // Right Control
        0xA5 or // Right Alt
        0x90;   // Num Lock

    private const int ForegroundPollIntervalMs = 10;
    private const int ForegroundPollTimeoutMs = 300;

    private static async Task<bool> WaitForForegroundAsync(nint targetWindow, CancellationToken cancellationToken)
    {
        for (var waited = 0; waited < ForegroundPollTimeoutMs; waited += ForegroundPollIntervalMs)
        {
            if (NativeMethods.GetForegroundWindow() == targetWindow)
            {
                return true;
            }
            await Task.Delay(ForegroundPollIntervalMs, cancellationToken).ConfigureAwait(false);
        }

        return NativeMethods.GetForegroundWindow() == targetWindow;
    }

    /// <summary>
    /// Built from virtual key codes, never from characters: sending the character 'v' resolves
    /// through the active layout and lands on a different physical key under Russian, AZERTY or
    /// Dvorak. Scan codes are filled in too, because DirectInput games, RDP and some virtual
    /// machines read the scan code and ignore the virtual key entirely.
    /// </summary>
    private static Input[] BuildPasteInputs(PasteMethod method, nint layout = 0) => method switch
    {
        PasteMethod.ControlShiftV =>
        [
            CreateKeyboardInput(VkControl, 0, layout),
            CreateKeyboardInput(VkShift, 0, layout),
            CreateKeyboardInput(VkV, 0, layout),
            CreateKeyboardInput(VkV, KeyEventKeyUp, layout),
            CreateKeyboardInput(VkShift, KeyEventKeyUp, layout),
            CreateKeyboardInput(VkControl, KeyEventKeyUp, layout)
        ],
        PasteMethod.ShiftInsert =>
        [
            CreateKeyboardInput(VkShift, 0, layout),
            CreateKeyboardInput(VkInsert, 0, layout),
            CreateKeyboardInput(VkInsert, KeyEventKeyUp, layout),
            CreateKeyboardInput(VkShift, KeyEventKeyUp, layout)
        ],
        _ =>
        [
            CreateKeyboardInput(VkControl, 0, layout),
            CreateKeyboardInput(VkV, 0, layout),
            CreateKeyboardInput(VkV, KeyEventKeyUp, layout),
            CreateKeyboardInput(VkControl, KeyEventKeyUp, layout)
        ]
    };

    private static Input CreateKeyboardInput(ushort keyCode, uint flags, nint layout = 0)
    {
        var scanCode = layout != 0
            ? (ushort)MapVirtualKeyEx(keyCode, MapVkToVsc, layout)
            : (ushort)MapVirtualKey(keyCode, MapVkToVsc);
        var effectiveFlags = flags;

        // Only take the scan-code path when the layout actually produced one. MapVirtualKey returns
        // 0 for keys the current layout does not expose, and a scan code of 0 with the flag set is
        // an event that reaches nobody.
        if (scanCode != 0)
        {
            effectiveFlags |= KeyEventScanCode;
            if (IsExtendedKey(keyCode))
            {
                effectiveFlags |= KeyEventExtendedKey;
            }
        }

        return new Input
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = keyCode,
                    ScanCode = scanCode,
                    Flags = effectiveFlags,
                    Time = 0,
                    ExtraInfo = InjectionSignature
                }
            }
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    // INPUT is a discriminated union. Including its largest member is required
    // so Marshal.SizeOf<Input>() is 40 bytes on x64, as SendInput expects.
    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationClass = 20;
    private const int TokenIntegrityLevelClass = 25;
    private const int TokenUiAccessClass = 26;
    private const int ErrorAccessDenied = 5;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, Input[] inputs, int inputSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyEx(uint code, uint mapType, nint dwhkl);

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        nint tokenHandle, int tokenInformationClass, out int tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        nint tokenHandle, int tokenInformationClass, nint tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll")]
    private static extern nint GetSidSubAuthorityCount(nint pSid);

    [DllImport("advapi32.dll")]
    private static extern nint GetSidSubAuthority(nint pSid, uint nSubAuthority);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
