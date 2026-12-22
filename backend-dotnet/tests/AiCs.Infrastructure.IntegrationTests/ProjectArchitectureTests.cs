using System.Xml.Linq;

namespace AiCs.Infrastructure.IntegrationTests;

public sealed class ProjectArchitectureTests
{
    [Fact]
    public void InfrastructureDependsOnApplicationWithoutApiDependency()
    {
        var project = LoadProject("src", "AiCs.Infrastructure", "AiCs.Infrastructure.csproj");
        var projectReferences = ProjectReferences(project);
        var packageReferences = PackageReferences(project);

        Assert.Equal(["AiCs.Application.csproj"], projectReferences);
        Assert.DoesNotContain("AiCs.Api.csproj", projectReferences);
        Assert.Contains("Compendium.Adapters.PostgreSQL", packageReferences);
        Assert.Contains("Compendium.Infrastructure", packageReferences);
        Assert.Contains("Npgsql", packageReferences);
    }

    private static XDocument LoadProject(params string[] pathParts) =>
        XDocument.Load(Path.Combine(FindRepositoryRoot(), Path.Combine(pathParts)));

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AiCs.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate AiCs.slnx from the test output directory.");
    }

    private static string[] PackageReferences(XDocument project) =>
        project.Descendants("PackageReference")
            .Select(reference => reference.Attribute("Include")?.Value
                ?? throw new InvalidDataException("PackageReference is missing Include."))
            .ToArray();

    private static string[] ProjectReferences(XDocument project) =>
        project.Descendants("ProjectReference")
            .Select(reference => Path.GetFileName(
                (reference.Attribute("Include")?.Value
                    ?? throw new InvalidDataException("ProjectReference is missing Include."))
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar)))
            .ToArray();
}
