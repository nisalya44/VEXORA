using System.Globalization;
using System.IO;
using System.Windows.Data;
namespace Vexora.App;

public sealed class FileNameConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
    {
        var path = value as string ?? "";
        return (p as string) == "ext"
            ? Path.GetExtension(path).TrimStart('.').ToUpperInvariant()
            : Path.GetFileNameWithoutExtension(path);
    }
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class SizeConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
    {
        double b = value is long l ? l : 0; string[] u = { "B", "KB", "MB", "GB" }; int i = 0;
        while (b >= 1024 && i < 3) { b /= 1024; i++; }
        return $"{b:0.#} {u[i]}";
    }
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class SameItemConverter : IMultiValueConverter
{
    public object Convert(object[] v, Type t, object p, CultureInfo c) =>
        v.Length == 2 && v[0] != null && Equals(v[0], v[1]) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public object[] ConvertBack(object v, Type[] t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Milliseconds (long?) -> 1:23:45 / 3:07. Unknown (null or not positive) shows a dash: durations are never invented.</summary>
public sealed class DurationConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
    {
        if (value is not long ms || ms <= 0) return "-";
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}" : $"{ts.Minutes}:{ts.Seconds:00}";
    }
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>A UTC DateTime? -> local "12 Mar 2026". Unknown shows a dash.</summary>
public sealed class ShortDateConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) =>
        value is DateTime d ? d.ToLocalTime().ToString("dd MMM yyyy", c) : "-";
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Picks the group-header template or the media-row template for a library list entry.</summary>
public sealed class LibraryEntryTemplateSelector : System.Windows.Controls.DataTemplateSelector
{
    public System.Windows.DataTemplate? HeaderTemplate { get; set; }
    public System.Windows.DataTemplate? RowTemplate { get; set; }
    public override System.Windows.DataTemplate? SelectTemplate(object item, System.Windows.DependencyObject container) =>
        item is LibraryEntry { IsHeader: true } ? HeaderTemplate : RowTemplate;
}
