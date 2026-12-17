# Shared helpers for the local PostgreSQL scripts. Dot-source this file; it defines functions only.
#
# Connection settings use PostgreSQL's standard environment variables, so psql and these scripts agree:
#   PGHOST (default localhost), PGPORT (default 5432), PGUSER (default postgres), PGPASSWORD (required).

function Resolve-Psql {
    param([string] $Psql)

    if ($Psql) {
        if (-not (Test-Path $Psql)) { throw "psql was not found at '$Psql'." }
        return (Resolve-Path $Psql).Path
    }

    $command = Get-Command psql -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }

    # The EDB Windows installer puts psql under Program Files but does not add it to PATH.
    $installed = Get-ChildItem 'C:\Program Files\PostgreSQL\*\bin\psql.exe' -ErrorAction SilentlyContinue |
        Sort-Object { [int]($_.Directory.Parent.Name -replace '\D', '') } -Descending |
        Select-Object -First 1
    if ($installed) { return $installed.FullName }

    throw 'psql was not found. Install PostgreSQL (see README.md), add its bin folder to PATH, or pass -Psql.'
}

function Get-PostgresSettings {
    param([string] $Database)

    if (-not $env:PGPASSWORD) {
        throw 'Set PGPASSWORD to the PostgreSQL password for PGUSER (default postgres) before running this script.'
    }

    $settings = [ordered]@{
        Host     = $(if ($env:PGHOST) { $env:PGHOST } else { 'localhost' })
        Port     = $(if ($env:PGPORT) { $env:PGPORT } else { '5432' })
        Username = $(if ($env:PGUSER) { $env:PGUSER } else { 'postgres' })
        Database = $Database
    }
    # psql reads the same values from the environment.
    $env:PGHOST = $settings.Host
    $env:PGPORT = $settings.Port
    $env:PGUSER = $settings.Username
    return $settings
}

function Get-NpgsqlConnectionString {
    param($Settings)
    return "Host=$($Settings.Host);Port=$($Settings.Port);Database=$($Settings.Database);Username=$($Settings.Username);Password=$($env:PGPASSWORD)"
}

function Invoke-Psql {
    param(
        [string] $Psql,
        [string] $Database,
        [string] $Sql,
        [switch] $Scalar
    )

    # The SQL goes through a temporary UTF-8 file: piping to a native program in Windows PowerShell
    # re-encodes text with the console code page.
    $file = [System.IO.Path]::GetTempFileName()
    try {
        [System.IO.File]::WriteAllText($file, $Sql, (New-Object System.Text.UTF8Encoding($false)))
        $arguments = @('-X', '-q', '-v', 'ON_ERROR_STOP=1', '-d', $Database, '-f', $file)
        if ($Scalar) { $arguments = @('-t', '-A') + $arguments }
        $output = & $Psql @arguments
        if ($LASTEXITCODE -ne 0) { throw "psql failed against database '$Database' (exit code $LASTEXITCODE)." }
        return $output
    }
    finally {
        Remove-Item $file -ErrorAction SilentlyContinue
    }
}
