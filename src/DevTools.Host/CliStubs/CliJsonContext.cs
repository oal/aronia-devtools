using System.Text.Json;
using System.Text.Json.Serialization;
using Aronia.Cli.Config;
using Aronia.Cli.Host;

namespace Aronia.Cli;

/// <summary>
/// Source-generated JSON for the copied CLI files. The options and the types match what
/// the CLI reads and writes in credentials.json and aronia.json, so both share those files.
/// </summary>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ProjectConfigFile))]
[JsonSerializable(typeof(Host.CredentialFile))]
[JsonSerializable(typeof(Host.MetaInfo))]
internal sealed partial class CliJsonContext : JsonSerializerContext;
