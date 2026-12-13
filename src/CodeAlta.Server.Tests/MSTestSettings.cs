// Each fixture starts a server with its own SQLite database.
[assembly: Parallelize(Workers = 4, Scope = ExecutionScope.MethodLevel)]
