using Xunit;

// CasPoolManager.SnapshotGate is process-wide. Parallel test classes could otherwise hold or
// contend for that static gate and make snapshot discovery/migration tests timing-dependent.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
