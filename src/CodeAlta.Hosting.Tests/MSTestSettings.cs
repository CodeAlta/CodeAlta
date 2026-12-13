// Limit concurrent hosts and their helper processes.
[assembly: Parallelize(Workers = 4, Scope = ExecutionScope.MethodLevel)]
