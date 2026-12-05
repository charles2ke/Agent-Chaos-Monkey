using Amazon;

namespace ChaosMonkey.Api.Evaluation;

/// <summary>
/// Configuration for the LLM used to judge agent resilience. Any OpenAI-compatible or
/// Anthropic-compatible endpoint can be plugged in, so the model is fully configurable.
/// Azure OpenAI / AI Foundry is a first-class provider and authenticates with Entra ID only, and
/// Amazon Bedrock (including Bedrock inside an AWS AI Factory) authenticates with AWS IAM only.
/// </summary>
public sealed class LlmOptions
{
    public const string SectionName = "Llm";

    /// <summary>The Entra ID scope used for Azure OpenAI / AI Foundry data-plane calls.</summary>
    public const string AzureScope = "https://cognitiveservices.azure.com/.default";

    /// <summary>The SigV4 service name used to sign Amazon Bedrock Runtime requests.</summary>
    public const string BedrockSigningService = "bedrock";

    /// <summary>
    /// "anthropic", "openai", "azure" for Azure OpenAI / AI Foundry with Entra ID, or "bedrock" for the Amazon
    /// Bedrock Converse API with the default AWS credential chain.
    /// </summary>
    public string Provider { get; set; } = "anthropic";

    public string Model { get; set; } = "claude-opus-4-1-20250805";

    /// <summary>Azure OpenAI deployment name. Falls back to <see cref="Model"/> when unset.</summary>
    public string? Deployment { get; set; }

    /// <summary>Azure OpenAI data-plane API version.</summary>
    public string ApiVersion { get; set; } = "2024-10-21";

    /// <summary>
    /// AWS Region used to sign Bedrock requests and to build the default Bedrock Runtime endpoint. Falls back to
    /// AWS_REGION or AWS_DEFAULT_REGION. Only the bedrock provider uses it.
    /// </summary>
    public string? Region { get; set; }

    /// <summary>
    /// Ignored by the Azure and Bedrock providers, which always use Entra ID or AWS IAM instead of a key.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Optional base URL override, e.g. http://localhost:11434/v1 for a local model. Required for
    /// the Azure provider, e.g. https://my-resource.openai.azure.com. For the Bedrock provider it is an optional
    /// HTTPS Bedrock Runtime endpoint, such as one inside an AWS AI Factory.
    /// </summary>
    public string? BaseUrl { get; set; }

    public int MaxTokens { get; set; } = 1500;

    /// <summary>
    /// Optional reasoning effort, such as low, medium or high, for a reasoning model behind the openai or azure
    /// provider. When set, requests carry reasoning_effort and cap output with max_completion_tokens instead of
    /// max_tokens. The anthropic provider ignores it.
    /// </summary>
    public string? ReasoningEffort { get; set; }

    public int TimeoutSeconds { get; set; } = 90;

    public bool IsAnthropic => string.Equals(Provider, "anthropic", StringComparison.OrdinalIgnoreCase);

    public bool IsAzure => string.Equals(Provider, "azure", StringComparison.OrdinalIgnoreCase);

    public bool IsBedrock => string.Equals(Provider, "bedrock", StringComparison.OrdinalIgnoreCase);

    /// <summary>Keyless providers authenticate with a platform identity and never send an API key.</summary>
    public bool IsKeyless => IsAzure || IsBedrock;

    /// <summary>How the judge authenticates, reported so a reviewer can confirm which credential is in play.</summary>
    public string Authentication => IsAzure ? "entra-id" : IsBedrock ? "aws-iam" : "api-key";

    /// <summary>The Azure deployment name, or the model name for every other provider.</summary>
    public string DeploymentOrModel => string.IsNullOrWhiteSpace(Deployment) ? Model : Deployment;

    public bool IsConfigured => IsAzure
        ? IsHttpsEndpoint(BaseUrl) && IsDeploymentName(DeploymentOrModel)
        : IsBedrock
        ? IsRegion(Region) && IsBedrockModelId(Model) && (string.IsNullOrWhiteSpace(BaseUrl) || IsHttpsEndpoint(BaseUrl))
        : !string.IsNullOrWhiteSpace(Model) &&
          (!string.IsNullOrWhiteSpace(ApiKey) || !string.IsNullOrWhiteSpace(BaseUrl));

    /// <summary>A deployment name is placed in the request path, so only safe characters are allowed.</summary>
    public static bool IsDeploymentName(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 100 && value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>
    /// A Bedrock model or inference profile ID, or an ARN, is placed in the request path, so only the characters
    /// those IDs use are allowed, and it must start with a letter or digit.
    /// </summary>
    public static bool IsBedrockModelId(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 256 && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/');

    /// <summary>An AWS Region name such as us-west-2. It is placed in the default host and the signing scope.</summary>
    public static bool IsRegion(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 32 &&
        value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    /// <summary>
    /// The Azure and Bedrock endpoints must be absolute HTTPS URLs without credentials, query or fragment.
    /// </summary>
    public static bool IsHttpsEndpoint(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);

    public Uri ResolveEndpoint(string? deploymentOrModel = null)
    {
        if (IsAzure)
        {
            var deployment = string.IsNullOrWhiteSpace(deploymentOrModel) ? DeploymentOrModel : deploymentOrModel.Trim();
            if (!IsHttpsEndpoint(BaseUrl) || !IsDeploymentName(deployment))
            {
                throw new InvalidOperationException(
                    "The Azure provider requires an HTTPS Llm:BaseUrl and a simple Llm:Deployment name.");
            }

            var version = string.IsNullOrWhiteSpace(ApiVersion) ? "2024-10-21" : ApiVersion.Trim();
            return new Uri($"{BaseUrl!.TrimEnd('/')}/openai/deployments/{Uri.EscapeDataString(deployment)}" +
                           $"/chat/completions?api-version={Uri.EscapeDataString(version)}");
        }

        if (IsBedrock)
        {
            var modelId = string.IsNullOrWhiteSpace(deploymentOrModel) ? Model : deploymentOrModel.Trim();
            var endpoint = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://bedrock-runtime.{Region}.amazonaws.com" : BaseUrl;
            if (!IsRegion(Region) || !IsBedrockModelId(modelId) || !IsHttpsEndpoint(endpoint))
            {
                throw new InvalidOperationException(
                    "The Bedrock provider requires an Llm:Region, a Bedrock model ID and, if set, an HTTPS Llm:BaseUrl.");
            }

            if (string.IsNullOrWhiteSpace(BaseUrl))
            {
                endpoint = $"https://bedrock-runtime.{Region}.{RegionEndpoint.GetBySystemName(Region).PartitionDnsSuffix}";
            }

            // The Converse API takes the same request shape for every Bedrock model, Claude and OpenAI included.
            return new Uri($"{endpoint.TrimEnd('/')}/model/{Uri.EscapeDataString(modelId)}/converse");
        }

        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl)
            ? (IsAnthropic ? "https://api.anthropic.com/v1" : "https://api.openai.com/v1")
            : BaseUrl.TrimEnd('/');

        var path = IsAnthropic ? "/messages" : "/chat/completions";
        return new Uri(baseUrl.TrimEnd('/') + path);
    }

    /// <summary>
    /// The host name the judge is called at, or null when the judge is not configured. It is a host name only, so
    /// it is safe to report and to save with each run as evidence of where judging happened.
    /// </summary>
    public string? EndpointHost
    {
        get
        {
            if (!IsConfigured) return null;
            try
            {
                return ResolveEndpoint().Host;
            }
            catch (UriFormatException)
            {
                return null;
            }
        }
    }
}
