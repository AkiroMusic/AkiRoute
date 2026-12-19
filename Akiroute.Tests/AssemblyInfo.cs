using Xunit;

// The suite mutates process-global test seams (AppLogger path/cap, settings
// save lock) and starts real engines; parallel classes make those races
// non-deterministic. Run serially instead of masking interference in single
// tests.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
