// Each host can open databases, start workers and run git.
[assembly: Parallelize(Workers = 4, Scope = ExecutionScope.MethodLevel)]
