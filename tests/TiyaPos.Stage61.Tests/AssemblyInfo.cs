using Xunit;

// PosDatabase tests select their temporary database through the process-wide
// TIYA_DB_PATH environment variable. Running different test classes in parallel
// can make them point at the same file and race during SQLite cleanup.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
