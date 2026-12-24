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

    public static Buttons FromGamepad(double horizontal, double vertical, int buttons)
    {
        Buttons result = Buttons.None;
        const double deadZone = 0.25;
        if (vertical < -deadZone) result |= Buttons.Forward;
        else if (vertical > deadZone) result |= Buttons.Back;
        if (horizontal < -deadZone) result |= Buttons.TurnLeft;
        else if (horizontal > deadZone) result |= Buttons.TurnRight;
        if ((buttons & (1 << 0)) != 0) result |= Buttons.Fire;
        if ((buttons & (1 << 1)) != 0) result |= Buttons.Use;
        if ((buttons & (1 << 2)) != 0) result |= Buttons.Run;
        if ((buttons & (1 << 3)) != 0) result |= Buttons.Pistol;
        if ((buttons & (1 << 4)) != 0) result |= Buttons.Shotgun;
        if ((buttons & (1 << 5)) != 0) result |= Buttons.Chaingun;
        return result;
    }
}
