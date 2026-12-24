namespace Pigeon.Architecture.Tests;

public sealed class SolutionTests
{
    [Fact]
    public void EveryProject_IsIncludedInSolution()
    {
        var inSolution = RepositoryLayout.SolutionProjectPaths().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = RepositoryLayout.Projects
            .Select(p => RepositoryLayout.RelativePath(p.FullPath))
            .Where(path => !inSolution.Contains(path))
            .ToList();

        Assert.True(missing.Count == 0,
            $"Проекты не добавлены в {RepositoryLayout.SolutionFileName}: {string.Join(", ", missing)}.");
    }

    /// <summary>
    /// Обратная сторона предыдущей проверки: скан каталогов должен находить каждый проект из решения.
    /// Иначе папка, не перечисленная в <see cref="RepositoryLayout"/>, молча выпадает из обеих
    /// проверок: проект не попадает в скан, и тест об этом молчит (#71).
    /// </summary>
    [Fact]
    public void EveryProjectInSolution_IsFoundByLayoutScan()
    {
        var scanned = RepositoryLayout.Projects
            .Select(p => RepositoryLayout.RelativePath(p.FullPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missed = RepositoryLayout.SolutionProjectPaths()
            .Where(path => !scanned.Contains(path))
            .ToList();

        Assert.True(missed.Count == 0,
            "Скан RepositoryLayout не находит проекты решения — их каталог не перечислен в LoadProjects, " +
            $"и проверка «все проекты в решении» их пропускает: {string.Join(", ", missed)}.");
    }
}
