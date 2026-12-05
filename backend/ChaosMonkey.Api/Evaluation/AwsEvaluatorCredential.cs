using Amazon.Runtime;
using Amazon.Runtime.Credentials;

namespace ChaosMonkey.Api.Evaluation;

/// <summary>
/// Supplies AWS credentials for the Amazon Bedrock judge. It exists so the evaluator never needs a Bedrock API key,
/// and so tests can substitute credentials without an AWS account.
/// </summary>
public interface IAwsEvaluatorCredential
{
    ValueTask<ImmutableCredentials> GetCredentialsAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Uses the default AWS credential chain, so the same code works with environment credentials, a shared profile,
/// an ECS task role, EKS Pod Identity or an EC2 instance profile, without storing secrets.
/// </summary>
public sealed class AwsDefaultChainEvaluatorCredential : IAwsEvaluatorCredential
{
    private readonly Func<Task<AWSCredentials>> _resolve;

    public AwsDefaultChainEvaluatorCredential() : this(() => DefaultAWSCredentialsIdentityResolver.GetCredentialsAsync()) { }

    public AwsDefaultChainEvaluatorCredential(Func<Task<AWSCredentials>> resolve) => _resolve = resolve;

    public async ValueTask<ImmutableCredentials> GetCredentialsAsync(CancellationToken cancellationToken)
    {
        // The resolver caches the chain, and the resolved credentials refresh themselves before they expire.
        var credentials = await _resolve().WaitAsync(cancellationToken).ConfigureAwait(false);
        return await credentials.GetCredentialsAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
