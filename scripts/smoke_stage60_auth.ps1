param([string]$Root = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$temp = Join-Path ([IO.Path]::GetTempPath()) ("tiya-smoke-" + [guid]::NewGuid())
$old = $env:TIYA_DB_PATH
try {
    New-Item -ItemType Directory -Force $temp | Out-Null
    $env:TIYA_DB_PATH = Join-Path $temp 'test.db'
    $project = (Join-Path $Root 'src/TiyaPos.Desktop/TiyaPos.Desktop.csproj').Replace('&','&amp;')
    @"
<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
<ItemGroup><ProjectReference Include="$project" /></ItemGroup>
</Project>
"@ | Set-Content (Join-Path $temp 'Smoke.csproj')
    @'
using TiyaPos.Services;
var db = new PosDatabase();
db.Initialize();
var auth = new AuthService(db);
auth.CreateInitialManager("admin","Admin","test-password-123");
if(auth.Authenticate("ADMIN","test-password-123").Status != LoginStatus.Success) throw new Exception("Login failed");
var actor = auth.Authenticate("admin","test-password-123").Session!;
auth.CreateSeller(actor,"seller","Seller","test-password-123");
bool duplicateRejected = false;
try { auth.CreateSeller(actor,"SELLER","Duplicate","test-password-123"); }
catch(InvalidOperationException) { duplicateRejected = true; }
if (!duplicateRejected) throw new Exception("Duplicate accepted");
for(int i=0;i<4;i++) if(auth.Authenticate("seller","wrong").Status != LoginStatus.InvalidCredentials) throw new Exception("Unexpected login status");
if(auth.Authenticate("seller","wrong").Status != LoginStatus.Locked) throw new Exception("Lockout failed");
Console.WriteLine("AUTH SMOKE PASSED");
'@ | Set-Content (Join-Path $temp 'Program.cs')
    & dotnet run --project (Join-Path $temp 'Smoke.csproj') --configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'Authentication smoke test failed' }
} finally {
    $env:TIYA_DB_PATH = $old
    if(Test-Path $temp) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
}

# Backup smoke coverage preparation
