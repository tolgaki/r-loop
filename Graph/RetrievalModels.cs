using System.Text.Json;
using System.Text.Json.Serialization;

namespace RetrievalLoop.Graph;

public class RetrievalRequest
{
    [JsonPropertyName("queryString")]
    public required string QueryString { get; set; }

    [JsonPropertyName("dataSource")]
    public required string DataSource { get; set; }

    [JsonPropertyName("filterExpression")]
    public string? FilterExpression { get; set; }

    [JsonPropertyName("resourceMetadata")]
    public List<string>? ResourceMetadata { get; set; }

    [JsonPropertyName("maximumNumberOfResults")]
    public int? MaximumNumberOfResults { get; set; }
}

public class RetrievalResponse
{
    [JsonPropertyName("retrievalHits")]
    public List<RetrievalHit> RetrievalHits { get; set; } = [];
}

public class RetrievalHit
{
    [JsonPropertyName("webUrl")]
    public string? WebUrl { get; set; }

    [JsonPropertyName("extracts")]
    public List<RetrievalExtract> Extracts { get; set; } = [];

    [JsonPropertyName("resourceType")]
    public string? ResourceType { get; set; }

    [JsonPropertyName("resourceMetadata")]
    public Dictionary<string, string>? ResourceMetadata { get; set; }

    [JsonPropertyName("sensitivityLabel")]
    public SensitivityLabel? SensitivityLabel { get; set; }
}

public class RetrievalExtract
{
    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("relevanceScore")]
    public double? RelevanceScore { get; set; }
}

public class SensitivityLabel
{
    [JsonPropertyName("sensitivityLabelId")]
    public string? SensitivityLabelId { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("toolTip")]
    public string? ToolTip { get; set; }

    [JsonPropertyName("priority")]
    public int? Priority { get; set; }

    [JsonPropertyName("color")]
    public string? Color { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RetrievalRequest))]
[JsonSerializable(typeof(RetrievalResponse))]
[JsonSerializable(typeof(RetrievalHit))]
[JsonSerializable(typeof(List<RetrievalHit>))]
internal partial class RetrievalJsonContext : JsonSerializerContext;
