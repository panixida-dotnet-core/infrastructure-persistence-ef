namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

internal static partial class QueryMetadataNames
{
    internal const string CollectionsNamespace = SystemNamespace + ".Collections";
    internal const string GenericCollectionsNamespace = CollectionsNamespace + ".Generic";

    private const string SystemNamespace = "System";
    private const string ConcurrentCollectionsNamespace = CollectionsNamespace + ".Concurrent";
    private const string ImmutableCollectionsNamespace = CollectionsNamespace + ".Immutable";
    private const string CompilerServicesNamespace = "System.Runtime.CompilerServices";
    private const string TasksNamespace = "System.Threading.Tasks";
    private const string LinqNamespace = SystemNamespace + ".Linq";
    private const string TextNamespace = SystemNamespace + ".Text";

    internal const string Exception = "System.Exception";
    internal const string GenericIComparable = "System.IComparable`1";
    internal const string HashCode = "System.HashCode";
    internal const string IAsyncDisposable = "System.IAsyncDisposable";
    internal const string IComparable = "System.IComparable";
    internal const string IDisposable = "System.IDisposable";
    internal const string IEquatable = "System.IEquatable`1";
    internal const string Index = "System.Index";
    internal const string Lazy = "System.Lazy`1";
    internal const string Random = "System.Random";
    internal const string Range = "System.Range";
    internal const string RelationalQueryableExtensions = "Microsoft.EntityFrameworkCore.RelationalQueryableExtensions";
    internal const string RuntimeHelpers = CompilerServicesNamespace + ".RuntimeHelpers";
}
