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
