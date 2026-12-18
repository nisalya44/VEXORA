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
