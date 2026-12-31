function Copy-ScenarioProfile([string]$Source, [string]$Destination) {
    Get-ChildItem -LiteralPath $Source | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $Destination -Recurse
    }
    foreach ($file in Get-ChildItem -LiteralPath $Source -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($Source, $file.FullName)
        [pscustomobject]@{
            Path = Join-Path $Destination $relative
            Hash = (Get-FileHash -LiteralPath $file.FullName).Hash
        }
    }
}

function Remove-UnchangedProfileCopies([string]$Work, [object[]]$Copies) {
    $pool = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../.kc/scratch/wpf-responsiveness'))
    $directory = [IO.DirectoryInfo]::new($Work)
    if ($directory.Parent.FullName -ne $pool) { throw 'Проверьте путь к папке измерений.' }
    while ($null -ne $directory) {
        if ($directory.LinkTarget -or $directory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'В пути к измерениям обнаружена ссылка.'
        }
        $directory = $directory.Parent
    }
    $prefix = [IO.Path]::GetFullPath($Work).TrimEnd('\') + '\'
    foreach ($copy in $Copies) {
        $file = [IO.FileInfo]::new($copy.Path)
        if (!$file.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Неверный путь к копии профиля.' }
        if (!$file.Exists -or $file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { continue }
        $parent = $file.Directory
        while ($parent -and !$parent.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -and $parent.FullName -ne $Work) {
            $parent = $parent.Parent
        }
        if (!$parent -or $parent.FullName -ne $Work) { continue }
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -eq $copy.Hash) { $file.Delete() }
    }
}
