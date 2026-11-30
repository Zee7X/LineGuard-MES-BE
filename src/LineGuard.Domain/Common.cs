namespace LineGuard.Domain;

/// <summary>Entities whose changes are recorded in the immutable audit trail.</summary>
public interface IAuditable
{
    Guid Id { get; }
}

/// <summary>Entities that can never be hard-deleted. Deletes are converted to soft deletes.</summary>
public interface ISoftDeletable
{
    bool IsDeleted { get; set; }
    DateTime? DeletedAtUtc { get; set; }
    Guid? DeletedBy { get; set; }
}

/// <summary>
/// Optimistic concurrency token. Portable across PostgreSQL and SQLite; regenerated on every update
/// by the persistence layer.
/// </summary>
public interface IConcurrencyAware
{
    Guid ConcurrencyToken { get; set; }
}

/// <summary>Marks a property that must never be written to the audit trail (e.g. password hashes).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AuditIgnoreAttribute : Attribute;

public abstract class Entity : IConcurrencyAware
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
}
