using AiDetect.Core.Analysis;
using AiDetect.Core.Model;
using AiDetect.Core.Signals;
using AiDetect.Languages.CSharp;

namespace AiDetect.Tests;

public class AnalyzerTests
{
    private static string DemoDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "samples", "demo")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir!.FullName, "samples", "demo");
    }

    private static MergeRequestData BuildMr(string variant, string commitTitle, string commitBody)
    {
        var root = DemoDir();
        var mr = new MergeRequestData { Title = commitTitle, HasMrMetadata = false };
        foreach (var file in Directory.GetFiles(Path.Combine(root, variant), "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(Path.Combine(root, variant), file).Replace('\\', '/');
            var content = File.ReadAllText(file);
            var basePath = Path.Combine(root, "base", rel);
            var old = File.Exists(basePath) ? File.ReadAllText(basePath) : null;
            mr.Changes.Add(new FileChange
            {
                OldPath = rel,
                NewPath = rel,
                IsNew = old is null,
                NewContent = content,
                OldContent = old,
                Diff = AiDetect.Core.Diff.LineDiff.BuildUnifiedDiff(old ?? "", content),
            });
        }

        foreach (var file in Directory.GetFiles(Path.Combine(root, "base"), "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(Path.Combine(root, "base"), file).Replace('\\', '/');
            mr.Repository.BaselineFiles.Add(new SourceFile { Path = rel, Content = File.ReadAllText(file) });
        }

        mr.Commits.Add(new CommitInfo { Sha = "abc123", Title = commitTitle, Message = commitTitle + "\n\n" + commitBody, AuthorName = "Dev" });
        return mr;
    }

    [Fact]
    public void ClaudeStyleFeature_ScoresHigh()
    {
        var mr = BuildMr("ai", "feat(discounts): add discount code support", "- Add entity\n- Add service\n- Add tests");

        var report = new MergeRequestAnalyzer(TestLanguages.Registry).Analyze(mr, new AnalyzerOptions { Parameters = new ModelParameters() });

        Assert.True(report.Probability > 0.85, $"P = {report.Probability:0.00}");
        Assert.Contains(report.TopAiSignals(10), s => s.Group == SignalGroup.Async);
    }

    [Fact]
    public void HumanStyleFeature_ScoresLow()
    {
        var mr = BuildMr("human", "добавил скидки", "");

        var report = new MergeRequestAnalyzer(TestLanguages.Registry).Analyze(mr, new AnalyzerOptions { Parameters = new ModelParameters() });

        // С версии 3 «за человека» говорят только ручные следы, поэтому порог — «не ИИ», а не «почти наверняка человек».
        Assert.True(report.Probability < 0.5, $"P = {report.Probability:0.00}");
        Assert.Contains(report.TopHumanSignals(10), s => s.Group == SignalGroup.HumanHabits);
    }

    [Fact]
    public void ProjectConvention_UbiquitousIdiomInProjectCode_IsNotAiEvidence()
    {
        // Код проекта уже повсеместно пишет так же (CancellationToken в каждом async-методе): MR, который следует правилам, не «ИИ».
        var mr = BuildMr("ai", "feat(discounts): add discount code support", "");
        var aiFiles = mr.Changes.Where(c => c.NewPath.EndsWith(".cs", StringComparison.Ordinal)).ToList();
        mr.Repository.BaselineFiles.Clear();
        for (int i = 0; i < 6; i++)
        {
            mr.Repository.BaselineFiles.AddRange(aiFiles.Select(c => new SourceFile { Path = $"legacy{i}/{c.NewPath}", Content = c.NewContent! }));
        }

        var report = new MergeRequestAnalyzer(TestLanguages.Registry).Analyze(mr, new AnalyzerOptions { Parameters = new ModelParameters() });

        var ct = Assert.Single(report.Signals, s => s.Id == "async.ct");
        Assert.Equal(0, ct.Contribution);
        Assert.Contains(SignalBuilder.ProjectConventionNote, ct.Detail);
    }

    [Theory]
    [InlineData(0.8, 0.7, 20, true)]
    [InlineData(0.8, 0.5, 20, false)]  // в проекте приём встречается, но не повсеместно
    [InlineData(0.8, 0.9, 5, false)]   // мало наблюдений в коде проекта
    [InlineData(-0.5, 0.9, 20, false)] // MR отклоняется к «человеку» — это не соглашение
    public void IsProjectConvention_RequiresUbiquityAndEnoughData(double e, double eBase, double n, bool expected) =>
        Assert.Equal(expected, SignalBuilder.IsProjectConvention(e, eBase, n));

    [Fact]
    public void ProjectProfile_IsPickedByGitLabProjectPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aidetect-profiles-" + Guid.NewGuid().ToString("N"));
        var previous = Environment.GetEnvironmentVariable("AIDETECT_PROFILES");
        Environment.SetEnvironmentVariable("AIDETECT_PROFILES", dir);
        try
        {
            ModelProfiles.ClearCache();
            var path = ModelProfiles.PathFor("Team/Shop", "csharp");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            new ModelParameters { Bias = 30, Description = "профиль" }.Save(path);

            var mr = BuildMr("human", "добавил скидки", "");
            mr.Source = "https://gitlab.example.com/team/shop/-/merge_requests/7";
            var analyzer = new MergeRequestAnalyzer(TestLanguages.Registry);

            var withProfile = analyzer.Analyze(mr, new AnalyzerOptions { Language = "csharp" });
            Assert.Equal("team/shop", withProfile.WeightsProfile);
            Assert.True(withProfile.Probability > 0.9, $"P = {withProfile.Probability:0.00}");

            // Явные веса важнее профиля.
            var explicitWeights = analyzer.Analyze(mr, new AnalyzerOptions { Language = "csharp", Parameters = new ModelParameters() });
            Assert.Null(explicitWeights.WeightsProfile);

            // Другой проект — общие веса.
            mr.Source = "https://gitlab.example.com/team/other/-/merge_requests/7";
            Assert.Null(analyzer.Analyze(mr, new AnalyzerOptions { Language = "csharp" }).WeightsProfile);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AIDETECT_PROFILES", previous);
            ModelProfiles.ClearCache();
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("https://git.example.com/ai/rnd/upcore/upcore.backend/-/merge_requests/2850", "ai/rnd/upcore/upcore.backend")]
    [InlineData("ai/rnd/upcore/upcore.backend", "ai/rnd/upcore/upcore.backend")]
    [InlineData("объединение: 1, 2", null)]
    [InlineData("", null)]
    public void ProjectPathOf_ParsesMrLinksAndPaths(string source, string? expected) =>
        Assert.Equal(expected, ModelProfiles.ProjectPathOf(source));

    [Fact]
    public void ProcessAndShapeSignals_AreOneSided_CodeSignalsStayTwoSidedInCSharp()
    {
        var mr = BuildMr("human", "добавил скидки", "");

        var report = new MergeRequestAnalyzer(TestLanguages.Registry).Analyze(mr, new AnalyzerOptions { Parameters = new ModelParameters() });

        // Короткий неформальный коммит, правки старых файлов и т.п. — односторонние сигналы: «за человека» не считаются.
        Assert.DoesNotContain(report.Signals, s => SignalBuilder.CoreOneSidedSignals.Contains(s.Id) && s.Contribution < 0);
        Assert.Contains(report.Signals, s => s.Id == "proc.commitStyle" && s.Contribution == 0 && s.Detail.Contains(SignalBuilder.OneSidedNote));
        // В C# сигналы кода двусторонние: ручные следы и «человеческий» стиль по-прежнему тянут к человеку.
        Assert.Null(TestLanguages.Registry.Get("csharp").HumanTraceSignals);
        Assert.Contains(report.Signals, s => s.Id == "habits.markers" && s.Contribution < 0);
    }

    [Fact]
    public void CoAuthoredTrailer_IsDecisive_ButCanBeIgnored()
    {
        var mr = BuildMr("human", "добавил скидки", "Co-Authored-By: Claude <noreply@anthropic.com>");

        var withArtifacts = new MergeRequestAnalyzer(TestLanguages.Registry).Analyze(mr, new AnalyzerOptions { Parameters = new ModelParameters() });
        var codeOnly = new MergeRequestAnalyzer(TestLanguages.Registry).Analyze(mr, new AnalyzerOptions { Parameters = new ModelParameters(), IgnoreArtifacts = true });

        Assert.True(withArtifacts.ArtifactsFound);
        Assert.True(withArtifacts.Probability > codeOnly.Probability + 0.3);
        Assert.DoesNotContain(codeOnly.Signals, s => s.Group == SignalGroup.Artifacts);
    }

    [Fact]
    public void GroupContribution_IsCapped()
    {
        var signals = Enumerable.Range(0, 10).Select(i => new SignalResult
        {
            Id = "x" + i, Group = SignalGroup.Naming, Title = "t", Evidence = 1, Reliability = 1, Weight = 1,
        }).ToList();

        var (groups, logit) = Scorer.Combine(signals, new ModelParameters());

        Assert.Equal(GroupInfo.Cap(SignalGroup.Naming), groups.Single().Capped);
        Assert.Equal(GroupInfo.Cap(SignalGroup.Naming) + new ModelParameters().Bias, logit, 6);
    }

    [Fact]
    public void FileGrowth_NewFilesCreatedInSingleCommits_AreReportedAsAiLike()
    {
        var mr = BuildMr("ai", "feat: discounts", "- a\n- b");
        mr.Commits.Clear();
        var newFiles = mr.Changes.Where(c => c.IsNew && c.Path.EndsWith(".cs")).Select(c => c.Path).ToList();
        mr.Commits.Add(new CommitInfo { Sha = "1", Title = "feat: code", Message = "feat: code", AuthorName = "Dev", ChangedPaths = newFiles.Take(3).ToList() });
        mr.Commits.Add(new CommitInfo { Sha = "2", Title = "test: tests", Message = "test: tests", AuthorName = "Dev", ChangedPaths = newFiles.Skip(3).ToList() });

        var report = new MergeRequestAnalyzer(TestLanguages.Registry).Analyze(mr, new AnalyzerOptions { Parameters = new ModelParameters() });

        var growth = Assert.Single(report.Signals, s => s.Id == "proc.fileGrowth");
        Assert.True(growth.Evidence > 0.5);
    }
}

public class EdgeCaseTests
{
    [Fact]
    public void MrWithoutCSharp_DoesNotCrash_AndWarnsAboutLittleCode()
    {
        var mr = new MergeRequestData { Title = "docs", HasMrMetadata = false };
        mr.Changes.Add(new FileChange { OldPath = "README.md", NewPath = "README.md", Diff = "@@ -1,1 +1,2 @@\n a\n+b\n", NewContent = "a\nb\n" });

        var report = new MergeRequestAnalyzer(TestLanguages.Registry).Analyze(mr, new AnalyzerOptions { Parameters = new ModelParameters() });

        Assert.InRange(report.Probability, 0, 1);
        Assert.Contains(report.Warnings, w => w.Contains("Мало добавленного"));
    }

    [Fact]
    public void MrWithOnlyDeletions_DoesNotCrash()
    {
        var mr = new MergeRequestData { Title = "cleanup" };
        mr.Changes.Add(new FileChange { OldPath = "A.cs", NewPath = "A.cs", IsDeleted = true, Diff = "@@ -1,2 +0,0 @@\n-class A {}\n-\n" });

        var report = new MergeRequestAnalyzer(TestLanguages.Registry).Analyze(mr, new AnalyzerOptions { Parameters = new ModelParameters() });

        Assert.Equal(0, report.FilesAnalyzed);
    }

    [Fact]
    public void EmptyMr_DoesNotCrash()
    {
        var report = new MergeRequestAnalyzer(TestLanguages.Registry).Analyze(new MergeRequestData(), new AnalyzerOptions { Parameters = new ModelParameters() });

        Assert.InRange(report.Probability, 0, 1);
    }

    [Fact]
    public void BrokenCSharp_IsStillAnalyzed()
    {
        var mr = new MergeRequestData();
        const string code = "public class A { public void M( { var x = ; } ";
        mr.Changes.Add(new FileChange { OldPath = "A.cs", NewPath = "A.cs", IsNew = true, NewContent = code, Diff = "@@ -0,0 +1,1 @@\n+" + code + "\n" });

        var report = new MergeRequestAnalyzer(TestLanguages.Registry).Analyze(mr, new AnalyzerOptions { Parameters = new ModelParameters() });

        Assert.Equal(1, report.FilesAnalyzed);
    }
}
