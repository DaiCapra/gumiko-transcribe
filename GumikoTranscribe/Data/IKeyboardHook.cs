namespace GumikoTranscribe.Data;

/// <summary>
/// Watches the keyboard system-wide for one key combination and reports when it goes down and up,
/// so it can be held. The main key's auto-repeat is always swallowed; the key itself only when the
/// combination says to consume it. The events are raised one at a time, in the order the keys were
/// pressed, on a background thread of the hook's own.
/// </summary>
public interface IKeyboardHook
{
    /// <summary>The combination went down. Raised once per hold.</summary>
    event Action? Pressed;

    /// <summary>The held combination was let go.</summary>
    event Action? Released;

    /// <summary>Esc went down while <see cref="CatchEscape"/> is on.</summary>
    event Action? EscapePressed;

    /// <summary>Starts watching, from any thread. Safe to call twice.</summary>
    void Install();

    void SetCombo(HotKey combo);

    /// <summary>
    /// While on, Esc is kept from other apps and raises <see cref="EscapePressed"/> instead, unless it is the
    /// hotkey's own key. Off by default.
    /// </summary>
    void CatchEscape(bool on);

    /// <summary>Stops reacting until <see cref="Resume"/>, for example while a shortcut box is recording keys. Ends a hold in progress.</summary>
    void Pause();

    void Resume();
}
