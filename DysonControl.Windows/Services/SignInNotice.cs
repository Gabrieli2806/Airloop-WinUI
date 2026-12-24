namespace DysonControl.Windows.Services;

/// <summary>
/// Tells the user, once, that the Dyson account wants a new sign-in. Until then
/// the fan cannot be reached and every rule would fail without a word. The mark
/// is saved with the device (<see cref="SavedDevice.NeedsSignIn"/>) and goes when
/// the fan answers again, or with the new sign-in, which saves the device anew.
/// </summary>
public sealed class SignInNotice(Func<IReadOnlyList<DysonConnection>> fans, Action save, Action show)
{
    private readonly object _gate = new();

    /// <summary>Call it for every change of a connection, on any thread.</summary>
    public void Update(DysonConnection fan)
    {
        bool tell = false;
        lock (_gate)
        {
            bool needed = fan.Device.NeedsSignIn;
            if (fan.Status == ConnectionStatus.AuthFailed)
                needed = true;
            else if (fan.IsReady)
                needed = false;     // not before: the tries in between say nothing yet
            if (needed == fan.Device.NeedsSignIn)
                return;

            // One account, one notice: the other fans expire with the first.
            tell = needed && !fans().Any(f => f.Device.NeedsSignIn);
            fan.Device.NeedsSignIn = needed;
        }
        save();
        if (tell)
        {
            SafeLog.Write("Sign-in needed: the user was told");
            show();
        }
    }
}
