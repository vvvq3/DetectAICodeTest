using System.Globalization;
using AiDetect.Core.Analysis;
using AiDetect.Core.Features;

namespace AiDetect.Core.Signals;

/// <summary>Сбор результатов признаков с учётом весов модели, базовой линии проекта и его конвенций.</summary>
public sealed class SignalBuilder(AnalysisContext ctx, ModelParameters parameters)
{
    public List<SignalResult> Results { get; } = [];

    public AnalysisContext Context => ctx;

    public List<ShiftItem> ShiftItems { get; } = [];

    public sealed record ShiftItem(string Id, string Title, double MrValue, double BaseValue, double Delta, Func<double, string> Format);

    /// <summary>Пояснение к одностороннему сигналу, у которого обнулена сторона «за человека».</summary>
    public const string OneSidedNote = "за человека не считается: так пишет и Claude по правилам проекта";

    /// <summary>Общий (не зависящий от языка) «ручной след»: коммиты-доделки «fix», «typo», «правки».</summary>
    public static readonly IReadOnlySet<string> CoreHumanTraceSignals = new HashSet<string> { "proc.fixups" };

    /// <summary>
    /// Сигналы формы MR и процесса, односторонние во всех языках: «за ИИ» считаются, «за человека» — нет.
    /// Правки старых файлов, короткие коммиты по шаблону задачи, обычное описание MR, рост файлов серией коммитов,
    /// неторопливый темп — так выглядит и работа с Claude: коммиты и описание часто пишет человек, а агент правит существующий код.
    /// </summary>
    public static readonly IReadOnlySet<string> CoreOneSidedSignals = new HashSet<string>
    {
        "mr.newFiles", "mr.layers", "mr.testsWithCode", "mr.testRatio", "mr.docs", "mr.componentKit", "mr.fullArchitecture",
        "mr.uniformity", "mr.barrel", "proc.commitStyle", "proc.description", "proc.fileGrowth", "proc.reviewResponse", "proc.speed",
    };

    /// <summary>
    /// Может ли сигнал свидетельствовать «за человека»: прямые следы — да; сигналы формы MR и процесса — нет;
    /// сигналы кода — да, если язык не задал список «ручных следов», иначе только «ручные следы» ядра и языка.
    /// </summary>
    public bool AllowsHumanEvidence(string id, SignalGroup group)
    {
        if (group == SignalGroup.Artifacts || CoreHumanTraceSignals.Contains(id))
        {
            return true;
        }

        if (CoreOneSidedSignals.Contains(id))
        {
            return false;
        }

        return ctx.Language.HumanTraceSignals is not { } traces || traces.Contains(id);
    }

    /// <summary>Кусочно-линейное отображение: значение humanAt → −1, aiAt → +1 (работает и для убывающих признаков).</summary>
    public static double Map(double x, double humanAt, double aiAt)
    {
        if (Math.Abs(aiAt - humanAt) < 1e-9)
        {
            return 0;
        }

        return Math.Clamp((2 * (x - humanAt) / (aiAt - humanAt)) - 1, -1, 1);
    }

    /// <summary>Надёжность по числу наблюдений: n/(n+k).</summary>
    public static double Rel(double n, double k) => n <= 0 ? 0 : n / (n + k);

    /// <summary>«1 раз», «3 раза», «5 раз».</summary>
    public static string Times(double count)
    {
        long n = (long)Math.Round(count);
        long mod100 = n % 100;
        long mod10 = n % 10;
        string word = mod100 is >= 11 and <= 14 ? "раз" : mod10 is >= 2 and <= 4 ? "раза" : "раз";
        return $"{n} {word}";
    }

    public static string Pct(double v) => (v * 100).ToString("0", CultureInfo.InvariantCulture) + "%";

    /// <summary>
    /// Поправка на норму проекта: если код проекта уже обладает тем же свойством (например, XML-doc обязателен по StyleCop),
    /// свидетельство ослабляется на alpha × свидетельство базовой линии.
    /// </summary>
    public static double AdjustForBaseline(double e, double? eBase, double alpha)
    {
        if (eBase is not { } eb || alpha <= 0 || e == 0 || Math.Sign(e) != Math.Sign(eb))
        {
            return e;
        }

        return Math.Sign(e) * Math.Max(0, Math.Abs(e) - (alpha * Math.Abs(eb)));
    }

    /// <summary>Пояснение к признаку, обнулённому как соглашение проекта.</summary>
    public const string ProjectConventionNote = "так пишут во всём проекте — соглашение команды, за ИИ не считается";

    /// <summary>Сколько наблюдений признака нужно в коде проекта, чтобы считать приём соглашением команды.</summary>
    public const double ProjectConventionMinObservations = 10;

    /// <summary>
    /// Порог «приём почти повсеместен в коде проекта»: свидетельство базовой линии (−1 — край «человек», +1 — край «ИИ»).
    /// 0.6 — доля в коде проекта прошла 80% пути от «человеческого» значения к «ИИ-значению».
    /// </summary>
    public const double ProjectConventionThreshold = 0.6;

    /// <summary>
    /// Соглашение проекта: приём, который в существующем коде почти повсеместен (CancellationToken в каждом async-методе,
    /// шаблонные логи, readonly, UtcNow…). MR, который ему следует, просто соблюдает правила команды — это не признак ИИ.
    /// Проверено на бэкенде, где человек, пишущий по правилам проекта, получал «ИИ» именно за эти признаки.
    /// </summary>
    public static bool IsProjectConvention(double e, double eBase, double baseObservations) =>
        e > 0 && baseObservations >= ProjectConventionMinObservations && eBase >= ProjectConventionThreshold;

    /// <summary>Ослабление признаков, которые в проекте обязательны по конвенциям (линтеры, форматтеры, commitlint).</summary>
    private double ConventionFactor(string id) => ctx.Conventions.Factor(id);

    public void TrackShift(string id, string title, double mrValue, double? baseValue, double e, double? eBase, Func<double, string> format)
    {
        if (baseValue is { } bv && eBase is { } eb)
        {
            ShiftItems.Add(new ShiftItem(id, title, mrValue, bv, (e - eb) / 2, format));
        }
    }

    public void Add(string id, SignalGroup group, string title, double evidence, double reliability, double defaultWeight, string detail,
        IReadOnlyList<CodeExample> examples, double? raw = null)
    {
        if (reliability <= 0)
        {
            return;
        }

        if (evidence < 0 && !AllowsHumanEvidence(id, group))
        {
            // Односторонний сигнал: «нет ИИ-признака» ≠ «человек». Сторона «за человека» обнуляется.
            evidence = 0;
            detail = string.IsNullOrEmpty(detail) ? OneSidedNote : $"{detail}; {OneSidedNote}";
        }

        double baseWeight = parameters.WeightFor(id, defaultWeight);
        double conventionFactor = ConventionFactor(id);
        Results.Add(new SignalResult
        {
            BaseWeight = baseWeight,
            ConventionFactor = conventionFactor,
            Id = id,
            Group = group,
            Title = title,
            Evidence = Math.Clamp(evidence, -1, 1),
            Reliability = Math.Clamp(reliability, 0, 1),
            Weight = baseWeight * conventionFactor,
            Detail = detail,
            Examples = examples,
            RawValue = raw,
        });
    }

    /// <summary>
    /// Признак-доля: hits / total (или hits / сумма totalKeys). При наличии базовой линии с тем же признаком
    /// свидетельство ослабляется (alpha) и признак попадает в расчёт «сдвига относительно проекта».
    /// </summary>
    public void Rate(string id, SignalGroup group, string ai, string human, string hits, string? total, double humanAt, double aiAt, double k,
        double weight, double alpha, Func<double, double, string> detail, string[]? totalKeys = null, string? exAi = null, string? exHuman = null,
        double minTotal = 1)
    {
        var a = ctx.Added;
        double t = Total(a, total, totalKeys);
        if (t < minTotal)
        {
            return;
        }

        double h = a[hits];
        double rate = h / t;
        double e = Map(rate, humanAt, aiAt);
        double eRaw = e;
        string baseNote = "";
        var bs = ctx.Baseline;
        if (bs is not null)
        {
            double bt = Total(bs, total, totalKeys);
            if (bt >= 3)
            {
                double bRate = bs[hits] / bt;
                double eb = Map(bRate, humanAt, aiAt);
                e = AdjustForBaseline(e, eb, alpha);
                baseNote = $" (в коде проекта: {Pct(bRate)})";
                if (ctx.Language.ProjectConventionSignals.Contains(id) && IsProjectConvention(e, eb, bt))
                {
                    e = 0;
                    baseNote += "; " + ProjectConventionNote;
                }
                if (alpha > 0)
                {
                    TrackShift(id, ShortTitle(ai), rate, bRate, eRaw, eb, Pct);
                }
            }
        }

        bool aiSide = eRaw >= 0;
        var exKey = aiSide ? exAi : exHuman;
        Add(id, group, aiSide ? ai : human, e, Rel(t, k), weight, detail(h, t) + baseNote,
            exKey is null ? [] : a.GetExamples(exKey), rate);
    }

    /// <summary>
    /// Как <see cref="Rate"/>, но доля считается функциями (сумма нескольких счётчиков и т.п.). Используется детекторами языков.
    /// </summary>
    public void RateBy(string id, SignalGroup group, string ai, string human, Func<CodeStats, double> hits, Func<CodeStats, double> total,
        double humanAt, double aiAt, double k, double weight, double alpha, Func<double, double, string> detail,
        IReadOnlyList<CodeExample>? aiExamples = null, IReadOnlyList<CodeExample>? humanExamples = null, double minTotal = 1)
    {
        var a = ctx.Added;
        double t = total(a);
        if (t < minTotal)
        {
            return;
        }

        double h = hits(a);
        double rate = h / t;
        double e = Map(rate, humanAt, aiAt);
        double eRaw = e;
        string baseNote = "";
        var bs = ctx.Baseline;
        if (bs is not null)
        {
            double bt = total(bs);
            if (bt >= 3)
            {
                double bRate = hits(bs) / bt;
                double eb = Map(bRate, humanAt, aiAt);
                e = AdjustForBaseline(e, eb, alpha);
                baseNote = $" (в коде проекта: {FormatRate(bRate)})";
                if (ctx.Language.ProjectConventionSignals.Contains(id) && IsProjectConvention(e, eb, bt))
                {
                    e = 0;
                    baseNote += "; " + ProjectConventionNote;
                }
                if (alpha > 0)
                {
                    TrackShift(id, ShortTitle(ai), rate, bRate, eRaw, eb, FormatRate);
                }
            }
        }

        bool aiSide = eRaw >= 0;
        Add(id, group, aiSide ? ai : human, e, Rel(t, k), weight, detail(h, t) + baseNote, (aiSide ? aiExamples : humanExamples) ?? [], rate);
    }

    /// <summary>Доля в процентах; малые плотности (на строку) — «N на 100 строк».</summary>
    private static string FormatRate(double v) => v < 0.05 && v > 0 ? (v * 100).ToString("0.##", CultureInfo.InvariantCulture) + " на 100" : Pct(v);

    private static double Total(CodeStats s, string? total, string[]? totalKeys)
    {
        if (totalKeys is not null)
        {
            return totalKeys.Sum(key => s[key]);
        }

        return total is null ? 0 : s[total];
    }

    private static string ShortTitle(string title)
    {
        var idx = title.IndexOfAny([':', '(']);
        var t = idx > 0 ? title[..idx] : title;
        return t.Length > 50 ? t[..47] + "..." : t.Trim();
    }
}
