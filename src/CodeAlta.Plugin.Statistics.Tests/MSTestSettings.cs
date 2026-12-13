// Bound the number of journal scans and SQLite stores open at once.
[assembly: Parallelize(Workers = 4, Scope = ExecutionScope.MethodLevel)]
