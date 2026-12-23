using System.Windows;
using System.Windows.Controls;
using Vexora.Core;
namespace Vexora.App;

/// <summary>The rule editor. It works on a copy; nothing changes until Save.</summary>
public sealed class SmartPlaylistWindow : Window
{
    private static readonly (SmartField Value, string Label)[] Fields =
    {
        (SmartField.MediaType, "Media type"), (SmartField.Format, "File format"), (SmartField.Favorite, "Favorite"), (SmartField.Tag, "Tag"),
        (SmartField.Title, "Title or file name"), (SmartField.Path, "Folder or path"), (SmartField.DateAdded, "Date added"),
        (SmartField.LastPlayed, "Last played"), (SmartField.Duration, "Length (minutes)"), (SmartField.Artist, "Artist"),
        (SmartField.Album, "Album"), (SmartField.FileState, "File state"),
        (SmartField.VideoType, "Movie / TV type"), (SmartField.Watched, "Watched"), (SmartField.Series, "TV series"),
    };

    private static string Label(SmartOperator op, SmartField f) => op switch
    {
        SmartOperator.Is => f == SmartField.Tag ? "has" : "is", SmartOperator.IsNot => f == SmartField.Tag ? "does not have" : "is not",
        SmartOperator.Contains => "contains", SmartOperator.NotContains => "does not contain",
        SmartOperator.GreaterThan => "longer than", SmartOperator.LessThan => "shorter than",
        SmartOperator.InLastDays => "in the last (days)", SmartOperator.NotInLastDays => "not in the last (days)",
        SmartOperator.Never => "not in history", SmartOperator.IsUnknown => "is not known", _ => "",
    };

    private readonly SmartPlaylist _draft;
    private readonly IReadOnlyList<LibraryRow> _rows;
    private readonly TextBox _name = new() { Height = 28, VerticalContentAlignment = VerticalAlignment.Center, MaxLength = SmartRules.MaxNameLength };
    private readonly ComboBox _match = new() { Width = 180, Height = 28 };
    private readonly ComboBox _sort = new() { Width = 180, Height = 28 };
    private readonly StackPanel _list = new();
    private readonly TextBlock _note = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button _save = new() { Content = "Save", IsDefault = true, MinWidth = 80 };
    private readonly List<Func<SmartCondition>> _readers = new();

    public SmartPlaylist Result => _draft;

    public SmartPlaylistWindow(SmartPlaylist source, IReadOnlyList<LibraryRow> rows)
    {
        _draft = source.Copy(); _rows = rows;
        Title = "Smart Playlist"; Width = 700; Height = 500; MinWidth = 660; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Bg"); SetResourceReference(ForegroundProperty, "Text");

        _name.Text = _draft.Name;
        _match.Items.Add("Match ALL rules"); _match.Items.Add("Match ANY rule"); _match.SelectedIndex = _draft.MatchAll ? 0 : 1;
        foreach (var s in new[] { "Name A - Z", "Name Z - A", "Size (largest)", "Date modified", "Date added", "Last played", "Type", "Duration" }) _sort.Items.Add(s);
        _sort.SelectedIndex = (int)_draft.Sort;
        _name.TextChanged += (_, _) => Check(); _match.SelectionChanged += (_, _) => Check();

        var add = Pill("Add rule"); add.HorizontalAlignment = HorizontalAlignment.Left;
        add.Click += (_, _) => { if (_readers.Count < SmartRules.MaxConditions) { Sync(); _draft.Conditions.Add(new SmartCondition(SmartField.MediaType, SmartOperator.Is, "Video")); Build(); } };

        var top = new StackPanel();
        top.Children.Add(new TextBlock { Text = "Name", Margin = new Thickness(0, 0, 0, 4) }); top.Children.Add(_name);
        var options = new WrapPanel { Margin = new Thickness(0, 10, 0, 10) };
        options.Children.Add(_match);
        options.Children.Add(new TextBlock { Text = "Sort by", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 8, 0) });
        options.Children.Add(_sort);
        top.Children.Add(options);

        var cancel = Pill("Cancel"); cancel.IsCancel = true; cancel.MinWidth = 80; cancel.Margin = new Thickness(0, 0, 8, 0);
        _save.SetResourceReference(StyleProperty, "PillButton");
        _save.Click += (_, _) => { Sync(); if (SmartRules.Validate(_draft) == null) DialogResult = true; };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancel); buttons.Children.Add(_save);
        var bottom = new StackPanel(); bottom.Children.Add(add); bottom.Children.Add(_note); bottom.Children.Add(buttons);

        var root = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(top); root.Children.Add(bottom);
        root.Children.Add(new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
        Build();
    }

    private static Button Pill(string text) { var b = new Button { Content = text }; b.SetResourceReference(StyleProperty, "PillButton"); return b; }

    private void Build()
    {
        _list.Children.Clear(); _readers.Clear();
        foreach (var condition in _draft.Conditions) AddRow(condition);
        Check();
    }

    private void AddRow(SmartCondition c)
    {
        var field = new ComboBox { Width = 150, Height = 28 };
        foreach (var f in Fields) field.Items.Add(f.Label);
        var op = new ComboBox { Width = 154, Height = 28, Margin = new Thickness(6, 0, 0, 0) };
        var holder = new ContentControl { Width = 180, Margin = new Thickness(6, 0, 0, 0), Focusable = false };
        var remove = Pill("Remove"); remove.Margin = new Thickness(6, 0, 0, 0);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(field); row.Children.Add(op); row.Children.Add(holder); row.Children.Add(remove);
        _list.Children.Add(row);

        var ops = new List<SmartOperator>();
        Func<string> value = () => c.Value;
        SmartField Field() => field.SelectedIndex < 0 ? SmartField.Unknown : Fields[field.SelectedIndex].Value;
        SmartOperator Op() => op.SelectedIndex < 0 || op.SelectedIndex >= ops.Count ? SmartOperator.Unknown : ops[op.SelectedIndex];

        void Editor(string initial)
        {
            string[]? choices = Field() switch
            {
                SmartField.MediaType => new[] { "Video", "Audio" }, SmartField.Favorite => new[] { "Yes", "No" },
                SmartField.FileState => new[] { "Present", "Missing" },
                SmartField.VideoType => new[] { "Movie", "TV episode", "Unmatched" }, SmartField.Watched => new[] { "Yes", "No" }, _ => null,
            };
            if (!SmartRules.NeedsValue(Op())) { holder.Content = null; value = () => ""; }
            else if (choices != null)
            {
                var box = new ComboBox { Height = 28 };
                foreach (var x in choices) box.Items.Add(x);
                box.SelectedItem = choices.FirstOrDefault(x => x.Equals(initial, StringComparison.OrdinalIgnoreCase)) ?? choices[0];
                box.SelectionChanged += (_, _) => Check();
                holder.Content = box; value = () => box.SelectedItem as string ?? "";
            }
            else
            {
                var box = new TextBox { Text = initial, Height = 28, VerticalContentAlignment = VerticalAlignment.Center, MaxLength = SmartRules.MaxValueLength };
                box.TextChanged += (_, _) => Check();
                holder.Content = box; value = () => box.Text.Trim();
            }
        }

        void Operators(SmartOperator wanted)
        {
            ops.Clear(); ops.AddRange(SmartRules.OperatorsFor(Field()));
            op.Items.Clear(); foreach (var o in ops) op.Items.Add(Label(o, Field()));
            op.SelectedIndex = Math.Max(0, ops.IndexOf(wanted));
        }

        field.SelectedIndex = Array.FindIndex(Fields, f => f.Value == c.Field);
        Operators(c.Operator); Editor(c.Value);
        field.SelectionChanged += (_, _) => { Operators(SmartOperator.Unknown); Editor(""); Check(); };
        op.SelectionChanged += (_, _) => { if (op.SelectedIndex >= 0) { Editor(value()); Check(); } };
        int index = _readers.Count;
        _readers.Add(() => new SmartCondition(Field(), Op(), value()));
        remove.Click += (_, _) => { Sync(); _draft.Conditions.RemoveAt(index); Build(); };
    }

    private void Sync()
    {
        _draft.Name = _name.Text.Trim(); _draft.MatchAll = _match.SelectedIndex != 1;
        _draft.Sort = (LibrarySort)Math.Max(0, _sort.SelectedIndex);
        _draft.Conditions = _readers.Select(r => r()).ToList();
    }

    private void Check()
    {
        if (_readers.Count != _draft.Conditions.Count) return;          // rows are still being built
        Sync();
        var problem = SmartRules.Validate(_draft);
        _save.IsEnabled = problem == null;
        _note.Text = problem ?? $"{SmartRules.Evaluate(_draft, _rows, DateTime.UtcNow).Count:N0} matching file(s) now.";
        if (_draft.Conditions.Any(c => c.Field is SmartField.Duration or SmartField.Artist or SmartField.Album))
            _note.Text += "\nLength, artist and album are only known for files whose details VEXORA has already read (select a file in Library).";
        _note.SetResourceReference(TextBlock.ForegroundProperty, problem == null ? "AccentHi" : "Muted");
    }
}
