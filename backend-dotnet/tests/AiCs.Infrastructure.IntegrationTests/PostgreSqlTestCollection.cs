namespace AiCs.Infrastructure.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class PostgreSqlTestCollection : ICollectionFixture<PostgreSqlFixture>
{
    public const string Name = "PostgreSQL";
}
