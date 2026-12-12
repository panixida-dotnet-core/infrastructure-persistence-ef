namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

[Flags]
internal enum QueryGuarantees
{
    None = 0,
    Sorted = 1,
    Mapped = 2,
    Both = Sorted | Mapped
}
