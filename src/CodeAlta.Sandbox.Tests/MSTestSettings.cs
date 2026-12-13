// A worker can start several processes of its own.
[assembly: Parallelize(Workers = 2, Scope = ExecutionScope.MethodLevel)]
