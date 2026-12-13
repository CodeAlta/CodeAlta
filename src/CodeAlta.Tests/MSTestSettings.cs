// Bound simultaneous hosts, databases and child processes even on machines with many cores.
[assembly: Parallelize(Workers = 4, Scope = ExecutionScope.MethodLevel)]
