using Xunit;

// The library's fake lag and loss (NetSystem.Simulate) is one setting for the whole process, and the tests that use it must not run beside the others.
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]
