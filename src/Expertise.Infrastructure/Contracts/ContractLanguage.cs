using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Expertise.Infrastructure.Contracts;

/// <summary>Сумма прописью на русском и казахском языках (для договоров и счетов).</summary>
public static class MoneyInWords
{
    private static readonly string[] RuUnitsMasc = ["", "один", "два", "три", "четыре", "пять", "шесть", "семь", "восемь", "девять"];
    private static readonly string[] RuUnitsFem = ["", "одна", "две", "три", "четыре", "пять", "шесть", "семь", "восемь", "девять"];
    private static readonly string[] RuTeens = ["десять", "одиннадцать", "двенадцать", "тринадцать", "четырнадцать", "пятнадцать",
        "шестнадцать", "семнадцать", "восемнадцать", "девятнадцать"];
    private static readonly string[] RuTens = ["", "", "двадцать", "тридцать", "сорок", "пятьдесят", "шестьдесят", "семьдесят", "восемьдесят", "девяносто"];
    private static readonly string[] RuHundreds = ["", "сто", "двести", "триста", "четыреста", "пятьсот", "шестьсот", "семьсот", "восемьсот", "девятьсот"];

    private static readonly (string One, string Few, string Many, bool Fem)[] RuScales =
    [
        ("", "", "", false),
        ("тысяча", "тысячи", "тысяч", true),
        ("миллион", "миллиона", "миллионов", false),
        ("миллиард", "миллиарда", "миллиардов", false)
    ];

    private static readonly string[] KkUnits = ["", "бір", "екі", "үш", "төрт", "бес", "алты", "жеті", "сегіз", "тоғыз"];
    private static readonly string[] KkTens = ["", "он", "жиырма", "отыз", "қырық", "елу", "алпыс", "жетпіс", "сексен", "тоқсан"];
    private static readonly string[] KkScales = ["", "мың", "миллион", "миллиард"];

    public static string Russian(long number)
    {
        if (number == 0) return "ноль";
        var parts = new List<string>();
        var groups = Groups(number);
        for (var scale = groups.Count - 1; scale >= 0; scale--)
        {
            var g = groups[scale];
            if (g == 0) continue;
            var (one, few, many, fem) = RuScales[scale];
            parts.Add(RuTriplet(g, fem || false));
            if (scale > 0)
                parts.Add(Plural(g, one, few, many));
        }
        return string.Join(' ', parts.Where(p => p.Length > 0));
    }

    private static string RuTriplet(int n, bool fem)
    {
        var w = new List<string> { RuHundreds[n / 100] };
        var rest = n % 100;
        if (rest is >= 10 and < 20)
            w.Add(RuTeens[rest - 10]);
        else
        {
            w.Add(RuTens[rest / 10]);
            w.Add((fem ? RuUnitsFem : RuUnitsMasc)[rest % 10]);
        }
        return string.Join(' ', w.Where(x => x.Length > 0));
    }

    public static string Plural(long n, string one, string few, string many)
    {
        var n100 = n % 100;
        var n10 = n % 10;
        if (n100 is >= 11 and <= 14) return many;
        return n10 switch { 1 => one, 2 or 3 or 4 => few, _ => many };
    }

    public static string Kazakh(long number)
    {
        if (number == 0) return "нөл";
        var parts = new List<string>();
        var groups = Groups(number);
        for (var scale = groups.Count - 1; scale >= 0; scale--)
        {
            var g = groups[scale];
            if (g == 0) continue;
            parts.Add(KkTriplet(g));
            if (scale > 0) parts.Add(KkScales[scale]);
        }
        return string.Join(' ', parts.Where(p => p.Length > 0));
    }

    private static string KkTriplet(int n)
    {
        var w = new List<string>();
        if (n / 100 > 0)
        {
            w.Add(KkUnits[n / 100]);
            w.Add("жүз");
        }
        w.Add(KkTens[n % 100 / 10]);
        w.Add(KkUnits[n % 10]);
        return string.Join(' ', w.Where(x => x.Length > 0));
    }

    private static List<int> Groups(long number)
    {
        if (number < 0) throw new ArgumentOutOfRangeException(nameof(number));
        var groups = new List<int>();
        while (number > 0)
        {
            groups.Add((int)(number % 1000));
            number /= 1000;
        }
        return groups;
    }

    public static string Digits(decimal amount) =>
        Math.Truncate(amount).ToString("#,0", new NumberFormatInfo { NumberGroupSeparator = " " });

    private static int Tiyn(decimal amount) => (int)Math.Round((amount - Math.Truncate(amount)) * 100);

    /// <summary>«1 500 000 (один миллион пятьсот тысяч) тенге 00 тиын».</summary>
    public static string TengeRu(decimal amount) =>
        $"{Digits(amount)} ({Russian((long)Math.Truncate(amount))}) тенге {Tiyn(amount):00} тиын";

    /// <summary>«1 500 000 (бір миллион бес жүз мың) теңге 00 тиын».</summary>
    public static string TengeKk(decimal amount) =>
        $"{Digits(amount)} ({Kazakh((long)Math.Truncate(amount))}) теңге {Tiyn(amount):00} тиын";
}

/// <summary>Даты в договорном формате.</summary>
public static class ContractDates
{
    private static readonly string[] RuMonthsGen = ["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа",
        "сентября", "октября", "ноября", "декабря"];
    private static readonly string[] KkMonths = ["қаңтар", "ақпан", "наурыз", "сәуір", "мамыр", "маусым", "шілде", "тамыз",
        "қыркүйек", "қазан", "қараша", "желтоқсан"];

    /// <summary>«17» декабря 2026 г.</summary>
    public static string Ru(DateOnly d) => $"«{d.Day:00}» {RuMonthsGen[d.Month - 1]} {d.Year} г.";

    /// <summary>2026 жылғы «17» желтоқсан</summary>
    public static string Kk(DateOnly d) => $"{d.Year} жылғы «{d.Day:00}» {KkMonths[d.Month - 1]}";

    /// <summary>17 желтоқсандағы — для «… № 5 сенімхат».</summary>
    public static string KkShortLocative(DateOnly d) => $"{d.Year} жылғы {d.Day} {KkMonths[d.Month - 1]}дағы";
}

/// <summary>
/// Подсказки для казахской редакции: перевод организационно-правовой формы, должности, частых
/// слов адреса. Результат — только черновое заполнение, пользователь может его поправить.
/// </summary>
public static class KazakhHints
{
    private static readonly (string Ru, string Kk)[] LegalForms =
    [
        ("ТОО", "ЖШС"), ("АО", "АҚ"), ("ИП", "ЖК"), ("ГУ", "ММ"), ("КГУ", "КММ"), ("РГУ", "РММ"),
        ("РГП", "РМК"), ("ГКП", "МКК"), ("КГП", "КМК"), ("ПК", "ӨК"), ("ОО", "ҚБ"), ("ЧУ", "ЖМ"), ("НАО", "КЕАҚ")
    ];

    /// <summary>«ТОО «Альфа Эксперт»» → «Альфа Эксперт» ЖШС».</summary>
    public static string OrganizationName(string ru)
    {
        ru = ru.Trim();
        foreach (var (r, k) in LegalForms)
        {
            if (ru.StartsWith(r + " ", StringComparison.Ordinal))
                return $"{ru[(r.Length + 1)..].Trim()} {k}";
            if (ru.EndsWith(" " + r, StringComparison.Ordinal))
                return $"{ru[..^(r.Length + 1)].Trim()} {k}";
        }
        return ru;
    }

    private static readonly Dictionary<string, string> Positions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Директор"] = "Директор",
        ["Генеральный директор"] = "Бас директор",
        ["Исполнительный директор"] = "Атқарушы директор",
        ["Председатель правления"] = "Басқарма төрағасы",
        ["Руководитель"] = "Басшы",
        ["Заместитель директора"] = "Директордың орынбасары",
        ["Президент"] = "Президент",
        ["Индивидуальный предприниматель"] = "Жеке кәсіпкер"
    };

    public static string Position(string ru) => Positions.TryGetValue(ru.Trim(), out var kk) ? kk : ru.Trim();

    private static readonly (Regex Pattern, string Replacement)[] AddressRules =
    [
        (new Regex(@"\bг\.\s*([А-ЯЁӘҒҚҢӨҰҮҺІ][\w-]+)"), "$1 қ."),
        (new Regex(@"\bгород\s+([А-ЯЁӘҒҚҢӨҰҮҺІ][\w-]+)"), "$1 қ."),
        (new Regex(@"\bрайон\s+([А-ЯЁӘҒҚҢӨҰҮҺІ][\w-]+)"), "$1 ауданы"),
        (new Regex(@"\b([А-ЯЁӘҒҚҢӨҰҮҺІ][\w-]+)\s+район\b"), "$1 ауданы"),
        (new Regex(@"\bмкр\.?\s*([\w-]+)"), "$1 ш/а"),
        (new Regex(@"\bпр(?:-т|\.|оспект)\s*([\w\s-]+?)(?=,|$)"), "$1 даңғылы"),
        (new Regex(@"\bул(?:\.|ица)\s*([\w\s-]+?)(?=,|$)"), "$1 көшесі"),
        (new Regex(@"\bд(?:\.|ом)\s*(\d+\w*)"), "$1 үй"),
        (new Regex(@"\bофис\s*(\d+\w*)"), "$1 кеңсе"),
        (new Regex(@"\bкв\.\s*(\d+\w*)"), "$1 пәтер"),
        (new Regex(@"\bРеспублика Казахстан\b"), "Қазақстан Республикасы")
    ];

    public static string Address(string ru)
    {
        var s = ru.Trim();
        foreach (var (pattern, replacement) in AddressRules)
            s = pattern.Replace(s, replacement);
        return s;
    }

    public static string City(string ru) => ru.Trim() switch
    {
        "Караганда" => "Қарағанды",
        "Актобе" => "Ақтөбе",
        "Кокшетау" => "Көкшетау",
        "Талдыкорган" => "Талдықорған",
        "Усть-Каменогорск" => "Өскемен",
        "Семей" => "Семей",
        "Костанай" => "Қостанай",
        "Кызылорда" => "Қызылорда",
        "Актау" => "Ақтау",
        "Уральск" => "Орал",
        "Петропавловск" => "Петропавл",
        "Туркестан" => "Түркістан",
        "Жезказган" => "Жезқазған",
        var x => x
    };
}

/// <summary>
/// Русский родительный падеж для «в лице директора Иванова Ивана Ивановича». Простые правила
/// для частых случаев; необычные ФИО пользователь поправит вручную в поле «в лице».
/// </summary>
public static class RussianCases
{
    public static bool IsFemale(string fullName)
    {
        var parts = Split(fullName);
        if (parts.Length >= 3)
        {
            var p = parts[2].ToLowerInvariant();
            if (p.EndsWith("вна") || p.EndsWith("чна") || p.EndsWith("кызы") || p.EndsWith("қызы")) return true;
            if (p.EndsWith("вич") || p.EndsWith("ич") || p.EndsWith("улы") || p.EndsWith("ұлы")) return false;
        }
        var surname = parts.FirstOrDefault()?.ToLowerInvariant() ?? "";
        return surname.EndsWith("ова") || surname.EndsWith("ева") || surname.EndsWith("ина") || surname.EndsWith("ая");
    }

    public static string FullNameGenitive(string fullName)
    {
        var parts = Split(fullName);
        if (parts.Length == 0) return "";
        var female = IsFemale(fullName);
        var result = new List<string> { Surname(parts[0], female) };
        if (parts.Length > 1) result.Add(FirstName(parts[1], female));
        if (parts.Length > 2) result.Add(Patronymic(string.Join(' ', parts[2..])));
        return string.Join(' ', result);
    }

    /// <summary>«директор» → «директора», «генеральный директор» → «генерального директора».</summary>
    public static string PositionGenitive(string position)
    {
        var words = Split(position.ToLowerInvariant());
        var output = new List<string>();
        var nounDone = false;
        foreach (var w in words)
        {
            if (nounDone) { output.Add(w); continue; }
            if (w.EndsWith("ый") || w.EndsWith("ий") || w.EndsWith("ой"))
                output.Add(w[..^2] + "ого");
            else
            {
                output.Add(NounMasc(w));
                nounDone = true;
            }
        }
        return string.Join(' ', output);
    }

    /// <summary>«Иванов Иван Иванович» → «И.И. Иванов».</summary>
    public static string ShortName(string fullName)
    {
        var parts = Split(fullName);
        if (parts.Length == 0) return "";
        var initials = string.Concat(parts.Skip(1).Take(2).Select(p => char.ToUpperInvariant(p[0]) + "."));
        return initials.Length == 0 ? parts[0] : $"{initials} {parts[0]}";
    }

    private static string[] Split(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Surname(string s, bool female)
    {
        var l = s.ToLowerInvariant();
        if (female)
        {
            if (l.EndsWith("ова") || l.EndsWith("ева") || l.EndsWith("ина") || l.EndsWith("ына")) return s[..^1] + "ой";
            if (l.EndsWith("ая")) return s[..^2] + "ой";
            return s;
        }
        if (l.EndsWith("ов") || l.EndsWith("ев") || l.EndsWith("ин") || l.EndsWith("ын")) return s + "а";
        if (l.EndsWith("ский") || l.EndsWith("цкий")) return s[..^2] + "ого";
        if (l.EndsWith("ий") || l.EndsWith("ый")) return s[..^2] + "ого";
        if (l.EndsWith('о') || l.EndsWith('у') || l.EndsWith('е') || l.EndsWith('и') || l.EndsWith('ы') || l.EndsWith("ко")) return s;
        if (l.EndsWith('а')) return s[..^1] + (SoftAfter(l[^2]) ? "и" : "ы");
        if (l.EndsWith('я')) return s[..^1] + "и";
        return NounMasc(s);
    }

    private static string FirstName(string s, bool female)
    {
        var l = s.ToLowerInvariant();
        if (l.EndsWith("ия")) return s[..^1] + "и";
        if (l.EndsWith('а')) return s[..^1] + (SoftAfter(l[^2]) ? "и" : "ы");
        if (l.EndsWith('я')) return s[..^1] + "и";
        if (female) return s; // женские имена на согласную не склоняются
        return NounMasc(s);
    }

    private static string Patronymic(string s)
    {
        var l = s.ToLowerInvariant();
        if (l.EndsWith("вич") || l.EndsWith("ич")) return s + "а";
        if (l.EndsWith("вна") || l.EndsWith("чна")) return s[..^1] + "ы";
        return s; // «… улы», «… кызы» не склоняются
    }

    private static string NounMasc(string s)
    {
        var l = s.ToLowerInvariant();
        if (l.EndsWith('ь') || l.EndsWith('й')) return s[..^1] + "я";
        if (l.Length > 0 && "бвгджзклмнпрстфхцчшщ".Contains(l[^1])) return s + "а";
        return s;
    }

    private static bool SoftAfter(char c) => "гкхжшщч".Contains(c);

    /// <summary>«действующего» / «действующей».</summary>
    public static string Acting(string fullName) => IsFemale(fullName) ? "действующей" : "действующего";

    /// <summary>«именуемое» для ТОО/АО, «именуемый» для ИП.</summary>
    public static string Named(string organizationName) =>
        organizationName.TrimStart().StartsWith("ИП ") || organizationName.Contains("предприниматель", StringComparison.OrdinalIgnoreCase)
            ? "именуемый"
            : "именуемое";
}

public static class TextUtil
{
    public static string Collapse(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    public static string Join(params string?[] parts) =>
        new StringBuilder().AppendJoin(", ", parts.Where(p => !string.IsNullOrWhiteSpace(p))).ToString();
}
