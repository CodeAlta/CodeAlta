// Several tests build plugins with their own dotnet processes.
[assembly: Parallelize(Workers = 2, Scope = ExecutionScope.MethodLevel)]
