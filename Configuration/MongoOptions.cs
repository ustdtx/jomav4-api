namespace jomav4_api.Configuration;

public sealed class MongoOptions
{
    public const string SectionName = "Mongo";

    public string ConnectionString { get; init; } = string.Empty;
    public string DatabaseName { get; init; } = "jomaV4";
}
