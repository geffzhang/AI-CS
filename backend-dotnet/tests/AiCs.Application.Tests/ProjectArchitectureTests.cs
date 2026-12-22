using System.Xml.Linq;

namespace AiCs.Application.Tests;

public sealed class ProjectArchitectureTests
{
    [Fact]
    public void ApplicationDependsOnDomainAndCompendiumAbstractions()
    {
        var project = LoadProject("src", "AiCs.Application", "AiCs.Application.csproj");

        Assert.Equal(["AiCs.Domain.csproj"], ProjectReferences(project));
        Assert.Contains("BCrypt.Net-Next", PackageReferences(project));
        Assert.Contains("Compendium.Abstractions", PackageReferences(project));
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
