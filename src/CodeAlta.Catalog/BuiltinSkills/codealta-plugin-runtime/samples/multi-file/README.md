# Multi-File Sample

Shows how to organize a CodeAlta source plugin across multiple C# files using .NET 11 file-based app directives (`#:include` and `#:exclude`) without creating a `.csproj` file.

- `plugin.cs` is the plugin entry file and pulls in `helpers/**/*.cs` while excluding `helpers/Ignored.cs`.
- `helpers/Formatter.cs` contains helper logic compiled into the same plugin assembly.
- Editing, adding, or removing files matched by `#:include` automatically invalidates the build cache and triggers a rebuild on reload or startup.
