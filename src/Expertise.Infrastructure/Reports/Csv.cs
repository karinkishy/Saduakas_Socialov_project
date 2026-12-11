using System.Globalization;
using System.Text;

namespace Expertise.Infrastructure.Reports;

/// <summary>
/// Выгрузка в CSV, которую Excel с русской локалью открывает без мастера импорта:
/// UTF-8 с BOM, разделитель «;», десятичная запятая.
/// </summary>
public static class Csv
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    public static byte[] Build(IEnumerable<string> header, IEnumerable<IEnumerable<object?>> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(';', header.Select(Escape)));
        foreach (var row in rows)
            sb.AppendLine(string.Join(';', row.Select(v => Escape(Format(v)))));

        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    private static string Format(object? value) => value switch
    {
        null => "",
        DateTime d => d.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", Ru),
        DateOnly d => d.ToString("dd.MM.yyyy", Ru),
        double d => d.ToString("0.##", Ru),
        IFormattable f => f.ToString(null, Ru),
        _ => value.ToString() ?? ""
    };

    /// <summary>
    /// Экранирование кавычек и защита от CSV-инъекций: ячейка, которая начинается с = + - @,
    /// иначе выполнилась бы в Excel как формула. Такие значения предваряются апострофом.
    /// </summary>
    public static string Escape(string value)
    {
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0]) && !IsNumber(value))
            value = "'" + value;
        return value.IndexOfAny([';', '"', '\n', '\r']) >= 0
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    private static bool IsNumber(string value) =>
        double.TryParse(value, NumberStyles.Number, Ru, out _);
}
