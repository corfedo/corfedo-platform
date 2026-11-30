using Corfedo.Contracts.Execution;

namespace Corfedo.Runtime.Execution;

/// <summary>Runs internal steps of the current admitted operation with its authority, each in a fresh scope.</summary>
public sealed class OperationSteps(OperationInvoker invoker, InvocationContext invocation, OperationAccess access)
{
    public async ValueTask<T> InvokeAsync<T>(IOperationStep<T> operation, CancellationToken cancellationToken)
    {
        var result = await invoker.InvokeStepAsync(operation, invocation.StepAuthority, cancellationToken);
        access.RecordStep();
        return result;
    }
}
