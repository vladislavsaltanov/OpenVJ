using System.Runtime.CompilerServices;

// Shell internals (backend slot table, mask coverage math, stress chain) are verified headlessly by the
// test project instead of being exposed publicly just for tests.
[assembly: InternalsVisibleTo("OpenVJ.Tests")]
