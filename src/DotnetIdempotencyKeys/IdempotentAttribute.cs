namespace DotnetIdempotencyKeys;

/// <summary>Endpoint metadata that opts an endpoint into idempotency-key handling.</summary>
public interface IIdempotencyMetadata
{
    /// <summary>Gets whether the key is mandatory; <c>null</c> falls back to <see cref="IdempotencyOptions.RequireKey"/>.</summary>
    bool? RequireKey { get; }
}

/// <summary>Marks a controller, action or minimal API handler as idempotent.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Delegate, AllowMultiple = false, Inherited = true)]
public sealed class IdempotentAttribute : Attribute, IIdempotencyMetadata
{
    private bool? _requireKey;

    /// <summary>Gets or sets whether requests without a key are rejected with 400.</summary>
    public bool RequireKey
    {
        get => _requireKey ?? false;
        set => _requireKey = value;
    }

    bool? IIdempotencyMetadata.RequireKey => _requireKey;
}

internal sealed class IdempotencyMetadata(bool? requireKey) : IIdempotencyMetadata
{
    public bool? RequireKey { get; } = requireKey;
}
