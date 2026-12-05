namespace DoomSharp;

public static class BrowserInput
{
    public static Buttons FromCode(string code) => code switch
    {
        "KeyW" or "ArrowUp" => Buttons.Forward, "KeyS" or "ArrowDown" => Buttons.Back,
        "KeyA" => Buttons.Left, "KeyD" => Buttons.Right,
        "ArrowLeft" => Buttons.TurnLeft, "ArrowRight" => Buttons.TurnRight,
        "KeyE" or "Space" => Buttons.Use, "ShiftLeft" or "ShiftRight" => Buttons.Run,
        "ControlLeft" or "ControlRight" or "Mouse0" => Buttons.Fire,
        "Digit1" => Buttons.Fist, "Digit2" => Buttons.Pistol, "Digit3" => Buttons.Shotgun,
        "Digit4" => Buttons.Chainsaw, "Digit5" => Buttons.Chaingun,
        "Digit6" => Buttons.RocketLauncher, "Digit7" => Buttons.PlasmaRifle,
        "Digit8" => Buttons.BFG9000,
        "Tab" => Buttons.Map, "KeyR" => Buttons.Restart, "F1" => Buttons.Menu,
        "F5" => Buttons.Save, "F9" => Buttons.Load, _ => Buttons.None
    };
}
