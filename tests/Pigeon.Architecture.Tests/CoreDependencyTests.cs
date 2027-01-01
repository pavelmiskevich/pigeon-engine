using System.Reflection;
using System.Text.RegularExpressions;

namespace Pigeon.Architecture.Tests;

/// <summary>
/// Правила зависимостей ядра (ТЗ §3.2, ADR-0013, ADR-0014): ядро не знает об ОС, UI, сети,
/// БД и DI-контейнере и зависит только от разрешённых проектов ядра.
/// </summary>
public sealed class CoreDependencyTests
{
    /// <summary>Разрешённые ссылки для каждого проекта ядра. Новый проект ядра добавляется сюда явно.</summary>
    private static readonly Dictionary<string, string[]> AllowedCoreReferences = new(StringComparer.Ordinal)
    {
        ["Pigeon.Common"] = [],
        ["Pigeon.Core"] = ["Pigeon.Common"],
        ["Pigeon.World.Abstractions"] = ["Pigeon.Common", "Pigeon.Core"],
        ["Pigeon.AI"] = ["Pigeon.Common", "Pigeon.Core", "Pigeon.World.Abstractions"],
        ["Pigeon.Simulation"] = ["Pigeon.Common", "Pigeon.Core", "Pigeon.AI", "Pigeon.World.Abstractions"],
        ["Pigeon.World.Desktop"] = ["Pigeon.Common", "Pigeon.Core", "Pigeon.World.Abstractions"],
        ["Pigeon.World.City.Generation"] = ["Pigeon.Common"],
        ["Pigeon.World.City"] = ["Pigeon.Common", "Pigeon.Core", "Pigeon.World.Abstractions", "Pigeon.World.City.Generation"],
    };

    /// <summary>Префиксы сборок, на которые ядро не может ссылаться даже транзитивно через свой код.</summary>
    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "System.Net",
        "System.Diagnostics.Process",
        "System.IO.Pipes",
        "System.Threading.Thread",
        "System.Windows",
        "Microsoft.Win32",
        "Microsoft.Data",
        "Microsoft.EntityFrameworkCore",
        "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.Hosting",
        "Microsoft.AspNetCore",
        "Avalonia",
        "SkiaSharp",
    ];

    /// <summary>
    /// Токены исходников, нарушающие независимость ядра от ОС (ТЗ §3.2): прямой P/Invoke и
    /// запросы о платформе. Сборки-ссылки их не ловят — атрибут живёт в исходном коде, а ссылки
    /// на него нет; запрещён был только banned-символами, где их не перечисляли (#71).
    /// </summary>
    private static readonly (string Name, string Pattern)[] PlatformDependencyRules =
    [
        ("P/Invoke (DllImport)", @"\bDllImport\b"),
        ("P/Invoke (LibraryImport)", @"\bLibraryImport\b"),
        ("RuntimeInformation", @"\bRuntimeInformation\b"),
        ("OperatingSystem", @"\bOperatingSystem\b"),
    ];

    public static TheoryData<string> CoreProjectNames() => new(AllowedCoreReferences.Keys);

    [Fact]
    public void CoreFlag_MatchesTheListOfCoreProjects()
    {
        var flagged = RepositoryLayout.Projects.Where(p => p.IsCore).Select(p => p.Name).Order(StringComparer.Ordinal);

        Assert.Equal(AllowedCoreReferences.Keys.Order(StringComparer.Ordinal), flagged);
    }

    [Theory]
    [MemberData(nameof(CoreProjectNames))]
    public void CoreProject_ReferencesOnlyAllowedProjects(string projectName)
    {
        var project = RepositoryLayout.Project(projectName);
        var forbidden = project.ProjectReferences.Except(AllowedCoreReferences[projectName], StringComparer.Ordinal).ToList();

        Assert.True(forbidden.Count == 0,
            $"{projectName} ссылается на запрещённые проекты: {string.Join(", ", forbidden)}. См. ТЗ §3.2.");
    }

    [Theory]
    [MemberData(nameof(CoreProjectNames))]
    public void CoreProject_HasNoPackageReferences(string projectName)
    {
        var project = RepositoryLayout.Project(projectName);

        Assert.True(project.PackageReferences.Count == 0,
            $"{projectName} подключает пакеты {string.Join(", ", project.PackageReferences)}. " +
            "Пакет в ядре — архитектурное решение: сначала ADR, затем исключение в этом тесте.");
    }

    [Theory]
    [MemberData(nameof(CoreProjectNames))]
    public void CoreAssembly_DoesNotReferenceForbiddenAssemblies(string projectName)
    {
        var references = Assembly.Load(new AssemblyName(projectName)).GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToList();

        var forbidden = references
            .Where(r => ForbiddenAssemblyPrefixes.Any(p => r.StartsWith(p, StringComparison.Ordinal))
                        || (r.StartsWith("Pigeon.", StringComparison.Ordinal) && !AllowedCoreReferences.ContainsKey(r)))
            .ToList();

        Assert.True(forbidden.Count == 0,
            $"{projectName} использует запрещённые сборки: {string.Join(", ", forbidden)}. См. ТЗ §3.2.");
    }

    [Theory]
    [MemberData(nameof(CoreProjectNames))]
    public void CoreAssembly_IsMarkedTrimmable(string projectName)
    {
        var isTrimmable = Assembly.Load(new AssemblyName(projectName))
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(a => a.Key == "IsTrimmable" && string.Equals(a.Value, "True", StringComparison.OrdinalIgnoreCase));

        Assert.True(isTrimmable, $"{projectName} должен собираться с IsTrimmable (ADR-0014).");
    }

    /// <summary>
    /// Ядро не знает об ОС (ТЗ §3.2): в его исходниках нет прямого P/Invoke и запросов о платформе —
    /// иначе эталонные хеши симуляции разъезжаются между Windows, macOS и WASM (ADR-0016).
    /// </summary>
    [Theory]
    [MemberData(nameof(CoreProjectNames))]
    public void CoreProject_SourcesHaveNoPlatformDependencies(string projectName)
    {
        var project = RepositoryLayout.Project(projectName);
        var directory = Path.GetDirectoryName(project.FullPath)!;

        var violations = Directory
            .EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .SelectMany(file => FindPlatformDependencies(File.ReadAllText(file), RepositoryLayout.RelativePath(file)))
            .ToList();

        Assert.True(violations.Count == 0,
            $"{projectName} зависит от ОС (ТЗ §3.2): {string.Join("; ", violations)}. " +
            "Платформенный код живёт за границей ядра — см. ADR-0013.");
    }

    /// <summary>
    /// Скан не пустая формальность: каждое правило находит подставное нарушение, а чистый код молчит.
    /// Без этой проверки тест выше мог бы молчать и о настоящем (#71 — проверки, которые ничего не проверяют).
    /// </summary>
    [Fact]
    public void PlatformDependencyScan_FindsPlantedViolations()
    {
        var planted = new (string Expected, string Source)[]
        {
            ("P/Invoke (DllImport)", "[DllImport(\"user32.dll\")] static extern short GetAsyncKeyState(int vKey);"),
            ("P/Invoke (LibraryImport)", "[LibraryImport(\"user32.dll\")] static partial int GetCursorPos(ref Point p);"),
            ("RuntimeInformation", "var platform = RuntimeInformation.OSDescription;"),
            ("OperatingSystem", "if (OperatingSystem.IsWindows()) { RunNative(); }"),
        };

        foreach (var (expected, source) in planted)
        {
            var found = FindPlatformDependencies(source, "Pigeon.Core/Planted.cs").ToList();
            Assert.Equal([$"{expected}: Pigeon.Core/Planted.cs:1"], found);
        }

        Assert.Empty(FindPlatformDependencies("var speed = cursor.X - previous.X;", "Pigeon.Core/Clean.cs"));
    }

    [Fact]
    public void BannedSymbols_CoverMathDoubleSingleAndRuntimeApis()
    {
        var lines = File.ReadAllLines(Path.Combine(RepositoryLayout.Root, "build", "BannedSymbols.Core.txt"))
            .Select(l => l.Split(';')[0].Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToHashSet(StringComparer.Ordinal);

        string[] required =
        [
            "T:System.MathF",
            "M:System.Math.SinCos(System.Double)",
            "M:System.Math.Asinh(System.Double)",
            "M:System.Math.Acosh(System.Double)",
            "M:System.Math.Atanh(System.Double)",
            "M:System.Double.Exp(System.Double)",
            "M:System.Double.Pow(System.Double,System.Double)",
            "M:System.Single.Sin(System.Single)",
            "M:System.Guid.NewGuid",
            "M:System.Guid.CreateVersion7",
            "T:System.Security.Cryptography.RandomNumberGenerator",
            "T:System.Threading.Tasks.Parallel",
            "T:System.Threading.PeriodicTimer",
            "P:System.Threading.Tasks.Task.Factory",
            "P:System.Environment.UserName",
            "P:System.Environment.MachineName",
            "P:System.Environment.CurrentDirectory",
            "P:System.Environment.OSVersion",
            "M:System.Environment.Exit(System.Int32)",
            "T:System.IO.RandomAccess",
            "T:System.IO.FileSystemWatcher",
            "T:System.IO.DriveInfo",
            "M:System.IO.Path.GetTempPath",
            "M:System.IO.Path.GetFullPath(System.String)",
        ];

        foreach (var symbol in required)
        {
            Assert.Contains(symbol, lines);
        }

        Assert.True(RepositoryLayout.Project("Pigeon.World.City.Generation").IsCore);
    }

    private static IEnumerable<string> FindPlatformDependencies(string source, string relativePath) =>
        PlatformDependencyRules
            .Select(rule => (rule.Name, Match: Regex.Match(source, rule.Pattern)))
            .Where(x => x.Match.Success)
            .Select(x => $"{x.Name}: {relativePath}:{source.Take(x.Match.Index).Count(c => c == '\n') + 1}");
}
