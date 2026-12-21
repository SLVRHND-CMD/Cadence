namespace ConsoleModePro.Services.Interfaces;

public enum GamepadAction
{
    MoveUp,
    MoveDown,
    MoveLeft,
    MoveRight,
    Confirm,
    Back,
    PrevSection,
    NextSection,
    LaunchSelected
}

public interface IGamepadInputService : IDisposable
{
    event EventHandler<GamepadAction>? ActionTriggered;
    void SetEnabled(bool enabled);
}
