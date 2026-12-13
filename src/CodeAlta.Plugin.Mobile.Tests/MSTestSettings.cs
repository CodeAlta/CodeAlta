// A test can start both a normal and a developer server.
[assembly: Parallelize(Workers = 2, Scope = ExecutionScope.MethodLevel)]
