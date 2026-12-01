using System.Collections.Concurrent;
using System.Text.Json;
using AiDetect.Core.Sources;

namespace AiDetect.Core.Analysis;

/// <summary>
/// Профили весов по репозиториям: веса, откалиброванные на размеченных MR конкретного проекта GitLab.
/// Лежат вне репозитория детектора (они получены из кода команды):
/// <c>~/.config/detectai/profiles/&lt;путь проекта&gt;/weights.&lt;язык&gt;.json</c>, каталог меняется переменной <c>AIDETECT_PROFILES</c>.
/// Если для проекта MR есть профиль, он заменяет общие веса языка; явные <c>--weights</c> важнее профиля.
/// </summary>
public static class ModelProfiles
{
    private static readonly ConcurrentDictionary<string, ModelParameters?> Cache = new(StringComparer.Ordinal);

    /// <summary>Каталог профилей: AIDETECT_PROFILES или ~/.config/detectai/profiles.</summary>
    public static string Directory =>
        Environment.GetEnvironmentVariable("AIDETECT_PROFILES") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "detectai", "profiles");

    /// <summary>Путь проекта GitLab из ссылки на MR («group/sub/project») или из самого пути; null — не GitLab.</summary>
    public static string? ProjectPathOf(string? sourceOrPath)
    {
        if (string.IsNullOrWhiteSpace(sourceOrPath))
        {
            return null;
        }

        var s = sourceOrPath.Trim();
        if (s.Contains("/merge_requests/", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return GitLabMergeRequestSource.ParseUrl(s).ProjectPath.ToLowerInvariant();
            }
            catch (SourceException)
            {
                return null;
            }
        }

        // Уже путь проекта: «ai/rnd/upcore/upcore.backend» (без схемы и хоста).
        return s.Contains("://", StringComparison.Ordinal) || s.Contains(' ') ? null : s.Trim('/').ToLowerInvariant();
    }

    /// <summary>Файл профиля проекта для языка.</summary>
    public static string PathFor(string projectPath, string languageId) =>
        Path.Combine(Directory, Path.Combine(projectPath.Trim('/').ToLowerInvariant().Split('/')), $"weights.{languageId}.json");

    /// <summary>Профиль проекта MR для языка или null, если его нет (или файл повреждён).</summary>
    public static (ModelParameters Parameters, string ProjectPath)? Find(string? mrSource, string languageId)
    {
        var project = ProjectPathOf(mrSource);
        if (project is null)
        {
            return null;
        }

        var path = PathFor(project, languageId);
        var parameters = Cache.GetOrAdd(path, p =>
        {
            if (!File.Exists(p))
            {
                return null;
            }

            try
            {
                return ModelParameters.Load(p);
            }
            catch (JsonException)
            {
                return null;
            }
        });
        return parameters is null ? null : (parameters, project);
    }

    /// <summary>Сбросить кэш (после калибровки нового профиля в том же процессе, в тестах).</summary>
    public static void ClearCache() => Cache.Clear();
}
