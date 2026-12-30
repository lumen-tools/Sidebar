namespace Sidebar;

/// <summary>
/// Whether the Xbox button is held on any controller, as Windows itself sees it: on the desktop through XInput, in Xbox mode
/// (where XInput brings nothing to a program in the background) through GameInput.
/// </summary>
internal sealed class XboxButton
{
    private readonly long[] _askAgain = new long[4]; // empty slots are slow to ask

    public bool Held
    {
        get
        {
            if (RealPad.InXboxMode)
            {
                GameInputPad.Read(out _); // starts it
                return GameInputPad.XboxHeld;
            }
            var now = Environment.TickCount64;
            for (uint slot = 0; slot < 4; slot++)
            {
                if (now < _askAgain[slot]) continue;
                if (Native.XInputGetStateWithGuide(slot, out var state) != 0) _askAgain[slot] = now + 1500;
                else if ((state.Gamepad.wButtons & 0x0400) != 0) return true;
            }
            return false;
        }
    }
}
