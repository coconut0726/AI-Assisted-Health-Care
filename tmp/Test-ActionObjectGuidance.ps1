$ErrorActionPreference = 'Stop'
$taskRoot = 'E:\Unity\AI-Assisted-Health-Care'
$script:guidanceAssemblyDirs = @(
    'E:\Unity\Unity\6000.6.4f1\Editor\Data\Managed\UnityEngine',
    'E:\Unity\Unity\6000.6.4f1\Editor\Data\Managed',
    (Join-Path $taskRoot 'Library/ScriptAssemblies')
)
$resolver = [Func[System.Runtime.Loader.AssemblyLoadContext, System.Reflection.AssemblyName, System.Reflection.Assembly]]{
    param($context, $assemblyName)
    foreach ($directory in $script:guidanceAssemblyDirs) {
        $candidate = Join-Path $directory ($assemblyName.Name + '.dll')
        if (Test-Path -LiteralPath $candidate) { return $context.LoadFromAssemblyPath($candidate) }
    }
    return $null
}
[System.Runtime.Loader.AssemblyLoadContext]::Default.add_Resolving($resolver)
try {
    [void][System.Reflection.Assembly]::LoadFrom((Join-Path $taskRoot 'tmp/Supply-Assembly-CSharp.dll'))
    $editorAssembly = [System.Reflection.Assembly]::LoadFrom((Join-Path $taskRoot 'tmp/Supply-Assembly-CSharp-Editor.dll'))
    $suite = $editorAssembly.GetType('AHC.VR.EditorTools.ActionObjectGuidanceChecks', $true)
    $count = $suite.GetMethod('Run').Invoke($null, [object[]]@([string](Join-Path $taskRoot 'Assets/_Project/Content/Procedures')))
    Write-Output "$count real V2/V3 object-cue protocol and presentation-policy checks passed."
} finally {
    [System.Runtime.Loader.AssemblyLoadContext]::Default.remove_Resolving($resolver)
}

