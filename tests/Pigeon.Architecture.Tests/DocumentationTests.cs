namespace Pigeon.Architecture.Tests;

/// <summary>
/// Документы не должны отставать от кода (ишью #56): стадия проекта в README, одно имя
/// каталога прототипов, номера задач в ADR, комментарий к ComputeLevel.
/// </summary>
public sealed class DocumentationTests
{
    private static string Read(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryLayout.Root, relativePath));

    [Fact]
    public void Readme_StatesCurrentStage_IsMvp1()
    {
        var readme = Read("README.md");

        Assert.DoesNotContain("стадии MVP-0", readme, StringComparison.Ordinal);
        Assert.Contains("MVP-1", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void Readme_LinksStatusDocument()
    {
        // status.md — документ «с чего продолжать»; без ссылки README теряет самый живой файл.
        Assert.Contains("docs/roadmap/status.md", Read("README.md"), StringComparison.Ordinal);
    }

    [Fact]
    public void Readme_TellsHowToRunPigeon()
    {
        var readme = Read("README.md");

        Assert.Contains("dotnet run --project src/Pigeon.Desktop", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void PrototypeCatalogue_HasOneNameInSolutionStructure()
    {
        // На диске каталог называется prototypes/ — документы не должны звать его spikes/.
        Assert.True(Directory.Exists(Path.Combine(RepositoryLayout.Root, "prototypes")),
            "Каталог prototypes/ должен существовать.");

        var spec = Read("docs/spec/PIGEON_Technical_Specification.md");
        Assert.DoesNotContain("spikes/", spec, StringComparison.Ordinal);
        Assert.Contains("prototypes/", spec, StringComparison.Ordinal);
    }

    [Fact]
    public void Mvp0Plan_CallsCataloguePrototypes()
    {
        var plan = Read("docs/roadmap/mvp-0.md");

        Assert.DoesNotContain("`spikes/`", plan, StringComparison.Ordinal);
        Assert.Contains("`prototypes/`", plan, StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptedAdr_KeepsTextButGainsDatedClarification()
    {
        // ADR-0012 принят: по docs/adr/README.md правка — раздел «Уточнение» с датой, а не переписывание.
        var adr = Read("docs/adr/0012-mvp-0-technical-foundation.md");

        Assert.Contains("## Уточнение", adr, StringComparison.Ordinal);
        Assert.Contains("`prototypes/`", adr, StringComparison.Ordinal);
    }

    [Fact]
    public void Adr0015_CitesAdvisorsTask_M112Issue36()
    {
        // M1.11 — установщик (#35), M1.12 — советники (#36). ADR советует принимать решение с советниками.
        var adr = Read("docs/adr/0015-autonomous-always-present.md");

        Assert.Contains("M1.12 (#36)", adr, StringComparison.Ordinal);
        Assert.DoesNotContain("M1.11 (#36)", adr, StringComparison.Ordinal);
    }

    [Fact]
    public void ComputeLevelComment_DoesNotClaimC13AffectsLevel()
    {
        // ComputeLevel убирает TaskbarGeometry из проверок и не добавляет обратно: комментарий
        // не должен обещать, что C13 берётся с экрана.
        var source = Read("src/Pigeon.World.Desktop/Screen/DesktopWorld.cs");

        Assert.DoesNotContain("C5 и C13 берутся", source, StringComparison.Ordinal);
        Assert.Contains("C5 берётся", source, StringComparison.Ordinal);
    }
}
