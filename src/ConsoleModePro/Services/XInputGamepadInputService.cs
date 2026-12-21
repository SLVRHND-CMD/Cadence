using System.Runtime.InteropServices;
using System.Windows.Threading;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed class GamepadButtonMapper
{
    public const ushort DpadUp = 0x0001;
    public const ushort DpadDown = 0x0002;
    public const ushort DpadLeft = 0x0004;
    public const ushort DpadRight = 0x0008;
    public const ushort LeftShoulder = 0x0100;
    public const ushort RightShoulder = 0x0200;
    public const ushort ButtonA = 0x1000;
    public const ushort ButtonB = 0x2000;
    public const ushort ButtonY = 0x8000;

    public const short StickDeadzone = 16384;
    public static readonly TimeSpan InitialRepeatDelay = TimeSpan.FromMilliseconds(400);
    public static readonly TimeSpan RepeatInterval = TimeSpan.FromMilliseconds(140);

    private ushort _prevButtons;
    private GamepadAction? _heldDirection;
    private TimeSpan _nextRepeatAt;

    public void Reset()
    {
        _prevButtons = 0;
        _heldDirection = null;
        _nextRepeatAt = TimeSpan.Zero;
    }

    public IReadOnlyList<GamepadAction> EvaluateActions(
        ushort buttons,
        short thumbLx,
        short thumbLy,
        TimeSpan elapsed)
    {
        var actions = new List<GamepadAction>(4);

        CheckRising(buttons, ButtonA, GamepadAction.Confirm, actions);
        CheckRising(buttons, ButtonB, GamepadAction.Back, actions);
        CheckRising(buttons, LeftShoulder, GamepadAction.PrevSection, actions);
        CheckRising(buttons, RightShoulder, GamepadAction.NextSection, actions);
        CheckRising(buttons, ButtonY, GamepadAction.LaunchSelected, actions);

        GamepadAction? direction = ResolveDirection(buttons, thumbLx, thumbLy);
        if (direction is null)
        {
            _heldDirection = null;
            _nextRepeatAt = TimeSpan.Zero;
        }
        else if (_heldDirection != direction)
        {
            _heldDirection = direction;
            _nextRepeatAt = elapsed + InitialRepeatDelay;
            actions.Add(direction.Value);
        }
        else if (elapsed >= _nextRepeatAt)
        {
            _nextRepeatAt = elapsed + RepeatInterval;
            actions.Add(direction.Value);
        }

        _prevButtons = buttons;
        return actions;
    }

    private void CheckRising(ushort current, ushort mask, GamepadAction action, List<GamepadAction> actions)
    {
        if ((current & mask) != 0 && (_prevButtons & mask) == 0)
        {
            actions.Add(action);
        }
    }

    private static GamepadAction? ResolveDirection(ushort buttons, short thumbLx, short thumbLy)
    {
        if ((buttons & DpadUp) != 0 || thumbLy >= StickDeadzone) return GamepadAction.MoveUp;
        if ((buttons & DpadDown) != 0 || thumbLy <= -StickDeadzone) return GamepadAction.MoveDown;
        if ((buttons & DpadLeft) != 0 || thumbLx <= -StickDeadzone) return GamepadAction.MoveLeft;
        if ((buttons & DpadRight) != 0 || thumbLx >= StickDeadzone) return GamepadAction.MoveRight;
        return null;
    }
}

public sealed unsafe class XInputGamepadInputService : IGamepadInputService
{
    private const uint ErrorSuccess = 0;
    private static readonly TimeSpan DisconnectedRetryInterval = TimeSpan.FromMilliseconds(2500);

    private readonly IAppLogger _logger;
    private readonly DispatcherTimer _timer;
    private readonly GamepadButtonMapper _mapper = new();
    private readonly long _startTicks = Environment.TickCount64;
    private readonly long[] _nextRetryTicks = new long[4];

    private nint _xinputHandle;
    private delegate* unmanaged[Stdcall]<uint, XInputState*, uint> _getState;
    private bool _loadAttempted;
    private bool _enabled;
    private bool _disposed;

    public event EventHandler<GamepadAction>? ActionTriggered;

    public XInputGamepadInputService(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _timer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _timer.Tick += OnPollTick;
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed || _enabled == enabled)
        {
            return;
        }

        _enabled = enabled;
        if (enabled)
        {
            EnsureLoaded();
            Array.Clear(_nextRetryTicks);
            _mapper.Reset();
            if (_getState != null)
            {
                _timer.Start();
            }
        }
        else
        {
            _timer.Stop();
            _mapper.Reset();
        }
    }

    private void EnsureLoaded()
    {
        if (_loadAttempted)
        {
            return;
        }

        _loadAttempted = true;
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string[] candidates = ["xinput1_4.dll", "xinput9_1_0.dll", "xinput1_3.dll"];
        foreach (string dll in candidates)
        {
            if (NativeLibrary.TryLoad(dll, out nint handle))
            {
                if (NativeLibrary.TryGetExport(handle, "XInputGetState", out nint proc))
                {
                    _xinputHandle = handle;
                    _getState = (delegate* unmanaged[Stdcall]<uint, XInputState*, uint>)proc;
                    return;
                }

                NativeLibrary.Free(handle);
            }
        }

        _logger.Warn("Gamepad", "XInput DLL not found; desktop controller navigation unavailable.");
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (!_enabled || _disposed || _getState == null)
        {
            return;
        }

        long nowTicks = Environment.TickCount64;
        XInputState activeState = default;
        bool found = false;

        for (uint i = 0; i < 4; i++)
        {
            if (_nextRetryTicks[i] != 0 && nowTicks < _nextRetryTicks[i])
            {
                continue;
            }

            XInputState state = default;
            if (_getState(i, &state) == ErrorSuccess)
            {
                _nextRetryTicks[i] = 0;
                activeState = state;
                found = true;
                break;
            }

            _nextRetryTicks[i] = nowTicks + (long)DisconnectedRetryInterval.TotalMilliseconds;
        }

        if (!found)
        {
            _mapper.Reset();
            return;
        }

        TimeSpan elapsed = TimeSpan.FromMilliseconds(Math.Max(0, nowTicks - _startTicks));
        IReadOnlyList<GamepadAction> actions = _mapper.EvaluateActions(
            activeState.Gamepad.Buttons,
            activeState.Gamepad.ThumbLx,
            activeState.Gamepad.ThumbLy,
            elapsed);

        for (int i = 0; i < actions.Count; i++)
        {
            if (!_enabled || _disposed)
            {
                break;
            }

            ActionTriggered?.Invoke(this, actions[i]);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnPollTick;
        _getState = null;

        if (_xinputHandle != 0)
        {
            NativeLibrary.Free(_xinputHandle);
            _xinputHandle = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLx;
        public short ThumbLy;
        public short ThumbRx;
        public short ThumbRy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }
}
