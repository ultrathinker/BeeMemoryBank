using System.Runtime.CompilerServices;

// Exposes internal members (notably IndexBuilder.SearchRankedReference, the authoritative BM25
// reference implementation kept for the differential parity oracle, and DefaultStemmer's
// inflection expansion for FtsQueryBuilder) to the Search test and Storage assemblies.
[assembly: InternalsVisibleTo("BeeMemoryBank.Search.Tests")]
[assembly: InternalsVisibleTo("BeeMemoryBank.Storage")]
