namespace Pigeon.AI.Jev;

/// <summary>Работает вне тика. Хост передаёт результат в Advice.Evaluate непосредственно перед выбором.</summary>
public static class AdvisorSession
{
    public static async Task<AdvisorResult> AskAsync(IDecisionAdvisor? advisor, DecisionRequest request,
        bool consent = false, bool hasKey = false, CancellationToken cancellationToken = default)
    {
        if (advisor is null || (advisor.Locality != AdvisorLocality.Local && (!consent || !hasKey)))
        {
            return new AdvisorResult(request.ContextVersion, AdvisorReason.Abstain);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var frozen = request with { Options = Array.AsReadOnly(request.Options.ToArray()) };
            return await advisor.AdviseAsync(frozen, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AdvisorResult(request.ContextVersion, AdvisorReason.Timeout);
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            return new AdvisorResult(request.ContextVersion, AdvisorReason.Unavailable);
        }
    }
}
