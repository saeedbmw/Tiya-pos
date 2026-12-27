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
var svc = new BackupService(db);
var backup = Path.Combine(Path.GetDirectoryName(db.DatabasePath)!,"snapshot.db");
void Exec(string sql) { using var c=db.OpenConnection(); using var cmd=c.CreateCommand(); cmd.CommandText=sql; cmd.ExecuteNonQuery(); }
long Count() { using var c=db.OpenConnection(); using var cmd=c.CreateCommand(); cmd.CommandText="SELECT COUNT(*) FROM products"; return (long)cmd.ExecuteScalar()!; }
void Require(bool v,string m) { if(!v) throw new Exception(m); }
var baseline=Count();
Exec("INSERT INTO products(name) VALUES('before')");
svc.CreateBackup(backup,actor);
Require(File.Exists(backup) && File.Exists(backup+".json"),"Backup missing");
bool collision=false; try { svc.CreateBackup(backup,actor); } catch(IOException) { collision=true; }
Require(collision,"Existing backup overwritten");
Exec("INSERT INTO products(name) VALUES('after')");
Require(Count()==baseline+2,"Mutation failed");
var invalid=Path.Combine(Path.GetDirectoryName(backup)!,"invalid.db"); File.WriteAllText(invalid,"not sqlite");
bool rejected=false; try { svc.Restore(invalid,actor); } catch(Microsoft.Data.Sqlite.SqliteException) { rejected=true; } catch(InvalidDataException) { rejected=true; }
Require(rejected && Count()==baseline+2,"Invalid restore changed data");
svc.Restore(backup,actor);
Require(Count()==baseline+1,"Restore failed");
Require(Directory.GetFiles(svc.DefaultBackupDirectory,"TIYA_BEFORE_RESTORE_*.db").Length==1,"Emergency snapshot missing");
Console.WriteLine("BACKUP RESTORE SMOKE PASSED");
'@ | Set-Content (Join-Path $temp 'Program.cs')
    & dotnet run --project (Join-Path $temp 'Smoke.csproj') --configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'Authentication smoke test failed' }
} finally {
    $env:TIYA_DB_PATH = $old
    if(Test-Path $temp) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
}

# Backup smoke coverage preparation
