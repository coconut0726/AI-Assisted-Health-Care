$ErrorActionPreference = 'Stop'
$root = 'E:\Unity\AI-Assisted-Health-Care'
[xml]$project = Get-Content -LiteralPath (Join-Path $root 'Assembly-CSharp.csproj') -Raw
$referencePaths = @($project.SelectNodes('//Reference/HintPath') | ForEach-Object {
    $path = $_.InnerText
    if (-not [IO.Path]::IsPathRooted($path)) { $path = Join-Path $root $path }
    if (Test-Path -LiteralPath $path) { [IO.Path]::GetFullPath($path) }
})
$referencePaths += @(Get-ChildItem -LiteralPath (Join-Path $root 'Library/ScriptAssemblies') -Filter '*.dll' |
    Where-Object { $_.Name -notlike 'Assembly-CSharp*' } | ForEach-Object { $_.FullName })
$referencePaths = @($referencePaths | Sort-Object -Unique)
$references = [Microsoft.CodeAnalysis.MetadataReference[]]@($referencePaths | ForEach-Object {
    [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($_)
})
$defines = [string[]]($project.SelectSingleNode('//DefineConstants').InnerText -split ';')
$parseOptions = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::Default.WithPreprocessorSymbols($defines)
$options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary).WithAllowUnsafe($true)
$runtimeFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'Assets/_Project/Runtime') -Recurse -Filter '*.cs')
$trees = [Microsoft.CodeAnalysis.SyntaxTree[]]@($runtimeFiles | ForEach-Object {
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([string](Get-Content -LiteralPath $_.FullName -Raw), $parseOptions, $_.FullName)
})
$runtime = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('Assembly-CSharp', $trees, $references, $options)
$runtimePath = Join-Path $root 'tmp/Supply-Assembly-CSharp.dll'
$stream = [IO.File]::Create($runtimePath)
try { $result = $runtime.Emit($stream) } finally { $stream.Dispose() }
if (-not $result.Success) {
    $result.Diagnostics | Where-Object Severity -eq Error | ForEach-Object { Write-Output $_.ToString() }
    throw 'Runtime compilation failed.'
}
Write-Output "$($runtimeFiles.Count) runtime scripts compiled against the installed Unity and package assemblies."
$references = [Microsoft.CodeAnalysis.MetadataReference[]]@($references + [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($runtimePath))
$editorFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'Assets/_Project/Editor') -Recurse -Filter '*.cs')
$trees = [Microsoft.CodeAnalysis.SyntaxTree[]]@($editorFiles | ForEach-Object {
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([string](Get-Content -LiteralPath $_.FullName -Raw), $parseOptions, $_.FullName)
})
$editor = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('Assembly-CSharp-Editor', $trees, $references, $options)
$stream = [IO.File]::Create((Join-Path $root 'tmp/Supply-Assembly-CSharp-Editor.dll'))
try { $result = $editor.Emit($stream) } finally { $stream.Dispose() }
if (-not $result.Success) {
    $result.Diagnostics | Where-Object Severity -eq Error | ForEach-Object { Write-Output $_.ToString() }
    throw 'Editor compilation failed.'
}
Write-Output "$($editorFiles.Count) Editor scripts compiled against the updated runtime and installed Unity assemblies."
