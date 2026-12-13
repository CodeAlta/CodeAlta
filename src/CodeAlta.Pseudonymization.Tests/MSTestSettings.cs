// Leave room for other assemblies while matching text and running classifiers.
[assembly: Parallelize(Workers = 4, Scope = ExecutionScope.MethodLevel)]
