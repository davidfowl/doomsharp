namespace DoomSharp;

[Flags]
public enum Buttons
{
    None = 0, Forward = 1, Back = 2, Left = 4, Right = 8, TurnLeft = 16, TurnRight = 32,
    Fire = 64, Use = 128, Run = 256, Restart = 512, Pistol = 1024, Shotgun = 2048, Map = 4096,
    Chaingun = 8192, RocketLauncher = 16384, Save = 32768, Load = 65536,
    Menu = 131072, PlasmaRifle = 262144, BFG9000 = 524288, Chainsaw = 1048576, Fist = 2097152
}
