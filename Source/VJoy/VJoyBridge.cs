namespace EdTouchPanel.VJoy;

/// <summary>
/// Wraps VJoyNative so the rest of the app never has to know whether a
/// real vJoy device is present. If the driver/DLL isn't there (not on
/// Windows, vJoy not installed, or no free device), this transparently
/// falls back to a "mock" mode that just logs what it would have done -
/// so you can build/test the touch UI and the Status.json feedback loop
/// before vJoy is even installed.
/// </summary>
public sealed class VJoyBridge
{
    private const int AxisMax = 32768;
    private const int AxisCenter = AxisMax / 2;

    // All 8 axes vJoy can expose on a device, regardless of which (if any)
    // config.json actually assigns to a control. Only "X" (throttle) is
    // driven by any control today - the rest are otherwise never touched
    // by this app at all.
    private static readonly string[] AllAxisNames = ["X", "Y", "Z", "RX", "RY", "RZ", "SL0", "SL1"];

    // Used only as a stand-in for the "how many buttons does the joystick
    // have" dropdown when there's no real vJoy device to ask (Mock mode) -
    // an arbitrary number just so local testing without vJoy installed
    // still has something to show. The real device's actual configured
    // count (whatever vJoyConf's "Number of Buttons" is currently set to)
    // always wins once a device is acquired.
    private const int MockButtonCountFallback = 32;

    private readonly ILogger<VJoyBridge> _log;
    private readonly uint _deviceId;
    public bool Mock { get; private set; }

    /// <summary>How many buttons this vJoy device is currently configured
    /// with (i.e. vJoyConf's "Number of Buttons", read live from the driver
    /// - never hardcoded, since that number changes whenever vJoyConf is
    /// reconfigured and the app restarted). Used to populate the panel's
    /// own "vJoy button" dropdown when adding/editing a control, so it can
    /// never suggest a button number the joystick doesn't actually have.</summary>
    public int ButtonCount { get; private set; } = MockButtonCountFallback;

    public VJoyBridge(ILogger<VJoyBridge> log, uint deviceId = 1)
    {
        _log = log;
        _deviceId = deviceId;
        Mock = !TryAcquireDevice();
        if (!Mock)
        {
            CenterAllAxes();
            var count = VJoyNative.GetVJDButtonNumber(_deviceId);
            if (count > 0)
            {
                ButtonCount = count;
            }
            else
            {
                _log.LogWarning("vJoy reported {Count} buttons for device {Id} - falling back to {Fallback}.",
                    count, _deviceId, MockButtonCountFallback);
            }
        }
    }

    private bool TryAcquireDevice()
    {
        try
        {
            if (!VJoyNative.vJoyEnabled())
            {
                _log.LogWarning("vJoy driver not enabled/installed - running in MOCK mode.");
                return false;
            }

            var status = VJoyNative.GetVJDStatus(_deviceId);
            if (status == VJoyNative.VJD_STAT_OWN)
            {
                return true; // already ours from a previous run
            }
            if (status != VJoyNative.VJD_STAT_FREE)
            {
                _log.LogWarning("vJoy device {Id} is not free (status={Status}) - running in MOCK mode.",
                    _deviceId, status);
                return false;
            }
            if (!VJoyNative.AcquireVJD(_deviceId))
            {
                _log.LogWarning("Could not acquire vJoy device {Id} - running in MOCK mode.", _deviceId);
                return false;
            }
            return true;
        }
        catch (DllNotFoundException)
        {
            _log.LogWarning("vJoyInterface.dll not found (expected on non-Windows, or vJoy not " +
                             "installed yet) - running in MOCK mode. The panel still works for testing.");
            return false;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Unexpected error talking to vJoy - running in MOCK mode.");
            return false;
        }
    }

    /// <summary>
    /// Sets every axis vJoy exposes to a dead-center value, including ones
    /// no control in config.json currently drives. Without this, an axis
    /// nobody ever calls SetAxis on sits at whatever raw value the driver
    /// handed out on acquire (not necessarily centered) - and Elite
    /// Dangerous's "press a button to bind it" screen samples the state of
    /// every axis at that instant, folding any axis that isn't dead-center
    /// into the binding as an extra combo requirement. That's how a plain
    /// button bind can come out as "[JOY N]+[-X-AXIS]+[+Y-AXIS]+...": ED
    /// isn't wrong about what it read, the axis genuinely wasn't centered.
    /// Called once at startup (and again on every reacquire) so no axis we
    /// aren't actively using can ever look "deflected" during a future
    /// bind capture. Any axis a real control does drive (X/throttle today)
    /// gets overwritten by its actual value the moment that control sends
    /// one, so this only matters for axes nothing else ever touches.
    /// </summary>
    private void CenterAllAxes()
    {
        foreach (var name in AllAxisNames)
        {
            var usage = VJoyNative.AxisUsageFor(name);
            if (!VJoyNative.SetAxis(AxisCenter, _deviceId, usage))
                _log.LogWarning("Could not center vJoy axis {Axis} at startup.", name);
        }
    }

    public void SetAxis(string axisName, double value)
    {
        value = Math.Clamp(value, 0.0, 1.0);
        if (Mock)
        {
            _log.LogInformation("[mock] axis {Axis} -> {Value:P0}", axisName, value);
            return;
        }
        var usage = VJoyNative.AxisUsageFor(axisName);
        var raw = Math.Clamp((int)Math.Round(value * AxisMax), 1, AxisMax);
        var ok = VJoyNative.SetAxis(raw, _deviceId, usage);
        if (ok)
            _log.LogInformation("axis {Axis} -> {Value:P0} (raw {Raw})", axisName, value, raw);
        else
            _log.LogWarning("vJoy rejected SetAxis({Raw}, device {Device}, axis {Axis}) - is device {Device} " +
                             "still owned by this app? (another app may have grabbed it, or it was reconfigured)",
                             raw, _deviceId, axisName, _deviceId);
    }

    public void PressButton(int buttonId)
    {
        if (Mock)
        {
            _log.LogInformation("[mock] button {Button} DOWN", buttonId);
            return;
        }
        var ok = VJoyNative.SetBtn(true, _deviceId, (byte)buttonId);
        if (ok)
            _log.LogInformation("button {Button} DOWN", buttonId);
        else
            _log.LogWarning("vJoy rejected SetBtn(true, device {Device}, button {Button}) - is the button " +
                             "count in vJoyConf actually >= {Button}, and is device {Device} still owned by " +
                             "this app?", _deviceId, buttonId, buttonId, _deviceId);
    }

    public void ReleaseButton(int buttonId)
    {
        if (Mock)
        {
            _log.LogInformation("[mock] button {Button} UP", buttonId);
            return;
        }
        var ok = VJoyNative.SetBtn(false, _deviceId, (byte)buttonId);
        if (ok)
            _log.LogInformation("button {Button} UP", buttonId);
        else
            _log.LogWarning("vJoy rejected SetBtn(false, device {Device}, button {Button})", _deviceId, buttonId);
    }

    /// <summary>Press then release a short time later - mimics a single
    /// keypress, which is what Elite Dangerous expects for a 'toggle'
    /// style binding (cargo scoop, lights, hardpoints, galaxy map, ...).
    /// The actual on/off state the UI displays comes from Status.json, not
    /// from this pulse, so there's nothing to get out of sync here.</summary>
    public async Task PulseButtonAsync(int buttonId, TimeSpan holdDuration)
    {
        PressButton(buttonId);
        await Task.Delay(holdDuration);
        ReleaseButton(buttonId);
    }
}
