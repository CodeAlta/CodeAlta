// The script limits are tested with CPU and allocation intensive runs.
[assembly: Parallelize(Workers = 2, Scope = ExecutionScope.MethodLevel)]
