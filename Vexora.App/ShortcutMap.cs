using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Turns the saved shortcut strings into a fast key lookup, and converts real key presses back into canonical strings.</summary>
public sealed class ShortcutMap
{
    private readonly Dictionary<(Key, ModifierKeys), string> _map = new();

    public void Rebuild(ShortcutSettings s)
    {
        _map.Clear();
        foreach (var a in ShortcutActions.All)
            if (TryParse(s.Get(a.Id), out var key, out var mods)) _map[(key, mods)] = a.Id;
    }

    public bool TryGet(Key key, ModifierKeys mods, out string id)
    {
        key = NormalizeNumpad(key);
        id = "";
        // Alt (menu access keys) or Windows held down means it is not one of our shortcuts.
        if (mods.HasFlag(ModifierKeys.Alt) || mods.HasFlag(ModifierKeys.Windows)) return false;
        if (_map.TryGetValue((key, mods), out var found)) { id = found; return true; }
        id = "";
        return false;
    }

    private static Key NormalizeNumpad(Key k) =>
        k >= Key.NumPad0 && k <= Key.NumPad9 ? (Key)((int)Key.D0 + ((int)k - (int)Key.NumPad0)) : k;

    public static bool TryParse(string? gesture, out Key key, out ModifierKeys mods)
    {
        key = Key.None; mods = ModifierKeys.None;
        if (string.IsNullOrEmpty(gesture) || !ShortcutGesture.TryNormalize(gesture, out var n, out _)) return false;
        var parts = n.Split('+');
        foreach (var p in parts[..^1]) mods |= p == "Ctrl" ? ModifierKeys.Control : ModifierKeys.Shift;
        return Enum.TryParse(parts[^1], true, out key);
    }

    /// <summary>Converts a key press into a canonical gesture, or explains why it can't be a shortcut.</summary>
    public static bool TryFromKeyEvent(Key key, ModifierKeys mods, out string normalized, out string error)
    {
        key = NormalizeNumpad(key);
        string token = key == Key.PageUp ? "PageUp" : key == Key.PageDown ? "PageDown"
                       : key == Key.OemOpenBrackets ? "OemOpenBrackets" : key == Key.OemCloseBrackets ? "OemCloseBrackets" : key.ToString();   // these have two enum names
        var text = (mods.HasFlag(ModifierKeys.Windows) ? "Win+" : "") + (mods.HasFlag(ModifierKeys.Alt) ? "Alt+" : "")
                   + (mods.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") + (mods.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + token;
        return ShortcutGesture.TryNormalize(text, out normalized, out error);
    }
}

/// <summary>One line in the Keyboard Shortcuts page.</summary>
public partial class ShortcutRow : ObservableObject
{
    public string ActionId { get; }
    public string Label { get; }
    public string Group { get; }
    public string Default { get; }

    [ObservableProperty] private string gesture = "";
    [ObservableProperty] private bool isCapturing;

    public ShortcutRow(ShortcutAction a, string current) { ActionId = a.Id; Label = a.Label; Group = a.Group; Default = a.Default; gesture = current; }

    public string GestureText => string.IsNullOrEmpty(Gesture) ? "Unassigned" : ShortcutGesture.Display(Gesture);
    public string ButtonText => IsCapturing ? "Press a key..." : GestureText;
    public string DefaultText => ShortcutGesture.Display(Default);
    public bool IsDefault => Gesture == Default;
    public bool CanReset => Gesture != Default;
    public bool IsAssigned => !string.IsNullOrEmpty(Gesture);

    partial void OnGestureChanged(string value)
    {
        OnPropertyChanged(nameof(GestureText));
        OnPropertyChanged(nameof(ButtonText));
        OnPropertyChanged(nameof(IsDefault));
        OnPropertyChanged(nameof(CanReset));
        OnPropertyChanged(nameof(IsAssigned));
    }
    partial void OnIsCapturingChanged(bool value) => OnPropertyChanged(nameof(ButtonText));
}
