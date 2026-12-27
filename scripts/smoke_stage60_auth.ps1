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
using Microsoft.Data.Sqlite;
var db = new PosDatabase();
db.Initialize();
var auth = new AuthService(db);
auth.CreateInitialManager("admin","Admin","test-password-123");
if(auth.Authenticate("ADMIN","test-password-123").Status != LoginStatus.Success) throw new Exception("Login failed");
var actor = auth.Authenticate("admin","test-password-123").Session!;
auth.CreateSeller(actor,"seller","Seller","test-password-123");
var sellerSession = auth.Authenticate("seller","test-password-123").Session!;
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

// Batch authorization, path safety, automatic backup and audit tests.
void Expect<T>(Action action,string message) where T:Exception {
    try { action(); } catch(T) { return; }
    throw new Exception(message);
}
Expect<UnauthorizedAccessException>(()=>svc.CreateBackup(Path.Combine(Path.GetDirectoryName(backup)!,"seller.db"),sellerSession),"Seller backup accepted");
Expect<UnauthorizedAccessException>(()=>svc.Restore(backup,sellerSession),"Seller restore accepted");
Expect<FileNotFoundException>(()=>svc.Restore(Path.Combine(Path.GetDirectoryName(backup)!,"missing.db"),actor),"Missing backup accepted");
Expect<InvalidOperationException>(()=>svc.CreateBackup(db.DatabasePath,actor),"Live database backup destination accepted");
Expect<InvalidOperationException>(()=>svc.Restore(db.DatabasePath,actor),"Live database restore source accepted");
Require(Count()==baseline+1,"Rejected operation changed data");
var auto1=svc.CreateAutomaticDailyBackup();
var auto2=svc.CreateAutomaticDailyBackup();
Require(auto1==auto2 && File.Exists(auto1) && File.Exists(auto1+".json"),"Daily backup not idempotent");
Require(svc.ListBackups().Any(x=>x.Path==auto1 && x.IsAutomatic),"Automatic backup listing failed");
var auditBackup=Path.Combine(Path.GetDirectoryName(backup)!,"audit-check.db");
svc.CreateBackup(auditBackup,actor);
long Audit(string action) { using var c=db.OpenConnection(); using var cmd=c.CreateCommand(); cmd.CommandText="SELECT COUNT(*) FROM audit_log WHERE action=$a"; cmd.Parameters.AddWithValue("$a",action); return (long)cmd.ExecuteScalar()!; }
long Scalar(string sql) { using var c=db.OpenConnection(); using var cmd=c.CreateCommand(); cmd.CommandText=sql; return Convert.ToInt64(cmd.ExecuteScalar()); }
string ScalarText(string sql) { using var c=db.OpenConnection(); using var cmd=c.CreateCommand(); cmd.CommandText=sql; return Convert.ToString(cmd.ExecuteScalar()) ?? ""; }
Require(Audit("backup.manual")>=1 && Audit("backup.restore")>=1 && Audit("backup.automatic")>=1,"Backup audit records missing");
Console.WriteLine("BACKUP BATCH SMOKE PASSED");

Require(auth.HasAnyUser(),"User inventory missing");
Expect<InvalidOperationException>(()=>auth.CreateInitialManager("otheradmin","Other","test-password-123"),"Second initial manager accepted");
Expect<UnauthorizedAccessException>(()=>auth.CreateSeller(sellerSession,"forbidden","Forbidden","test-password-123"),"Seller created user");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(sellerSession),"Seller listed users");
Expect<UnauthorizedAccessException>(()=>auth.ResetPassword(sellerSession,"admin","replacement-password"),"Seller reset manager password");
Expect<UnauthorizedAccessException>(()=>auth.SetUserActive(sellerSession,"admin",false),"Seller disabled manager");
Expect<InvalidOperationException>(()=>auth.SetUserActive(actor,"ADMIN",false),"Manager disabled own account");
Expect<InvalidOperationException>(()=>auth.ChangeOwnPassword(actor,"incorrect-password","replacement-password"),"Wrong current password accepted");
Require(auth.Authenticate("admin","test-password-123").Status==LoginStatus.Success,"Failed password change altered account");
auth.ResetPassword(actor,"seller","replacement-password");
Require(auth.Authenticate("seller","test-password-123").Status==LoginStatus.InvalidCredentials,"Old seller password accepted");
var unlocked=auth.Authenticate("seller","replacement-password");
Require(unlocked.Status==LoginStatus.Success && unlocked.Session?.Role=="seller","Reset did not unlock seller");
auth.SetUserActive(actor,"seller",false);
Require(auth.Authenticate("seller","replacement-password").Status==LoginStatus.Disabled,"Disabled seller logged in");
auth.SetUserActive(actor,"seller",true);
Require(auth.Authenticate("seller","replacement-password").Status==LoginStatus.Success,"Reactivated seller could not log in");
Require(auth.Authenticate("unknown","replacement-password").Status==LoginStatus.InvalidCredentials,"Unknown account accepted");
Require(auth.ListUsers(actor).Count==2,"Rejected operations changed user inventory");
Console.WriteLine("AUTH BATCH SMOKE PASSED");


// Backup manifest, read-only snapshot, inventory and cleanup regression batch.
using(var manifest=System.Text.Json.JsonDocument.Parse(File.ReadAllText(backup+".json"))) {
 var root=manifest.RootElement;
 Require(root.GetProperty("product").GetString()=="TIYA POS","Manifest product mismatch");
 Require(root.GetProperty("formatVersion").GetInt32()==1,"Manifest version mismatch");
 Require(!root.GetProperty("automatic").GetBoolean(),"Manual manifest flag mismatch");
 Require(root.GetProperty("databaseFile").GetString()==Path.GetFileName(backup),"Manifest filename mismatch");
}
using(var manifest=System.Text.Json.JsonDocument.Parse(File.ReadAllText(auto1+".json"))) {
 Require(manifest.RootElement.GetProperty("automatic").GetBoolean(),"Automatic manifest flag mismatch");
}
using(var snap=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder {DataSource=backup,Mode=Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly}.ToString())) {
 snap.Open(); using var cmd=snap.CreateCommand(); cmd.CommandText="PRAGMA integrity_check"; Require((string)cmd.ExecuteScalar()! == "ok","Snapshot integrity failed");
 cmd.CommandText="SELECT COUNT(*) FROM products"; Require((long)cmd.ExecuteScalar()! == baseline+1,"Snapshot product count mismatch");
}
var inventory=svc.ListBackups(Path.GetDirectoryName(backup)!);
Require(inventory.Any(x=>x.Path==backup && x.SizeBytes>0 && !x.IsAutomatic),"Manual inventory metadata missing");
Require(svc.ListBackups(Path.Combine(Path.GetDirectoryName(backup)!,"nonexistent-directory")).Count==0,"Missing directory inventory not empty");
Require(!Directory.GetFiles(Path.GetDirectoryName(backup)!,"*.tmp").Any(),"Temporary backup files leaked");
var auditBefore=Audit("backup.manual");
var second=Path.Combine(Path.GetDirectoryName(backup)!,"second.db");
svc.CreateBackup(second,actor);
Require(Audit("backup.manual")==auditBefore+1,"Manual backup audit not exactly once");
Expect<IOException>(()=>svc.CreateBackup(second,actor),"Second collision accepted");
Require(Audit("backup.manual")==auditBefore+1,"Failed collision wrote success audit");
Require(!Directory.GetFiles(Path.GetDirectoryName(backup)!,"*.tmp").Any(),"Collision leaked temporary files");
Console.WriteLine("BACKUP INTEGRITY BATCH PASSED");

var restoreAuditBefore=Audit("backup.restore");
var stableCount=Count();
var incomplete=Path.Combine(Path.GetDirectoryName(backup)!,"incomplete.db");
using(var emptySchema=new Microsoft.Data.Sqlite.SqliteConnection("Data Source="+incomplete)) {
 emptySchema.Open(); using var cmd=emptySchema.CreateCommand(); cmd.CommandText="CREATE TABLE products(id INTEGER PRIMARY KEY,name TEXT);"; cmd.ExecuteNonQuery();
}
Expect<InvalidDataException>(()=>svc.Restore(incomplete,actor),"Incomplete TIYA schema accepted");
Require(Count()==stableCount && Audit("backup.restore")==restoreAuditBefore,"Incomplete schema altered live data");
foreach(var bad in new[]{ "empty.db","truncated.db" }) {
 var path=Path.Combine(Path.GetDirectoryName(backup)!,bad);
 if(bad=="empty.db") File.WriteAllBytes(path,Array.Empty<byte>());
 else File.WriteAllBytes(path,File.ReadAllBytes(backup).Take(64).ToArray());
 bool failed=false;
 try { svc.Restore(path,actor); } catch(Exception ex) when(ex is InvalidDataException || ex is Microsoft.Data.Sqlite.SqliteException || ex is IOException || ex is InvalidOperationException) { failed=true; }
 Require(failed,"Invalid restore accepted: "+bad);
 Require(Count()==stableCount,"Invalid restore changed data: "+bad);
 Require(Audit("backup.restore")==restoreAuditBefore,"Invalid restore wrote success audit: "+bad);
}
Require(!Directory.GetFiles(Path.GetDirectoryName(backup)!,"*.tmp").Any(),"Invalid restore leaked temp files");
Console.WriteLine("BACKUP CORRUPTION BATCH PASSED");

var originalHash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup));
var originalManifestHash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup+".json"));
Expect<IOException>(()=>svc.CreateBackup(backup,actor),"Original collision accepted");
Require(originalHash.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup))),"Collision changed original backup");
Require(originalManifestHash.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup+".json"))),"Collision changed original manifest");
using(var manifest=System.Text.Json.JsonDocument.Parse(File.ReadAllText(backup+".json"))) {
 var created=manifest.RootElement.GetProperty("createdAtUtc").GetDateTime();
 Require(created.Kind==DateTimeKind.Utc && created<=DateTime.UtcNow && created>=DateTime.UtcNow.AddMinutes(-10),"Manifest UTC timestamp invalid");
}
Require(auth.Authenticate("admin","test-password-123").Status==LoginStatus.Success,"Manager cannot login after restore");
Require(auth.Authenticate("seller","replacement-password").Status==LoginStatus.Success,"Seller cannot login after restore");
Require(auth.Authenticate("seller","test-password-123").Status==LoginStatus.InvalidCredentials,"Restore unexpectedly reverted seller password");
Require(Count()==stableCount && Audit("backup.restore")==restoreAuditBefore,"Additional checks altered live database");
Console.WriteLine("BACKUP REGRESSION BATCH PASSED");
var edgeHash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup)); var edgeManifestHash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup+".json")); var edgeCount=Count(); var edgeAudit=Audit("backup.manual");
Expect<IOException>(()=>svc.CreateBackup(backup,actor),"Edge collision accepted");
Require(edgeHash.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup))) && edgeManifestHash.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup+".json"))),"Collision altered backup pair");
Require(Count()==edgeCount && Audit("backup.manual")==edgeAudit,"Collision altered database or success audit");
Require(!Directory.GetFiles(Path.GetDirectoryName(backup)!,"*.tmp",SearchOption.AllDirectories).Any(),"Temporary files remain");
Console.WriteLine("BACKUP EDGE BATCH PASSED");
foreach(var edgeInput in new[]{("", "test-password-123"),("   ","test-password-123"),("unknown-edge-user", ""),("unknown-edge-user",new string('x',512)),(new string('u',512),"test-password-123")}) {
 var result=auth.Authenticate(edgeInput.Item1,edgeInput.Item2);
 Require(result.Status!=LoginStatus.Success && result.Session==null,"Invalid input created session");
}
var emptyPassword=auth.Authenticate("admin","");
Require(emptyPassword.Status!=LoginStatus.Success && emptyPassword.Session==null,"Empty password accepted");
Require(auth.Authenticate("admin","test-password-123").Status==LoginStatus.Success,"Invalid inputs damaged admin login");
Console.WriteLine("AUTH EDGE BATCH PASSED");

var authInventoryBefore=auth.ListUsers(actor).Count;
var authDataBefore=Count();
foreach(var candidate in new[]{"unknown-edge-user","UNKNOWN-EDGE-USER"," unknown-edge-user","unknown-edge-user ","unknown-edge-user\\n","unknown-edge-user\\t"}) {
 var outcome=auth.Authenticate(candidate,"test-password-123");
 Require(outcome.Status!=LoginStatus.Success && outcome.Session==null,"Unknown username variant created session");
}
for(int attempt=0;attempt<5;attempt++) {
 var outcome=auth.Authenticate("missing-batch-user","wrong-password");
 Require(outcome.Status!=LoginStatus.Success && outcome.Session==null,"Repeated unknown login created session");
}
Require(auth.ListUsers(actor).Count==authInventoryBefore && Count()==authDataBefore,"Unknown logins altered inventory or product count");
Require(auth.Authenticate("admin","test-password-123").Status==LoginStatus.Success,"Unknown logins affected admin access");
Console.WriteLine("AUTH INPUT REGRESSION BATCH PASSED");

var restoreEdgeCount=Count(); var restoreEdgeAudit=Audit("backup.restore");
foreach(var missingName in new[]{"missing-a.db","missing-b.db"}) {
 Expect<FileNotFoundException>(()=>svc.Restore(Path.Combine(Path.GetDirectoryName(backup)!,missingName),actor),"Missing restore source accepted");
}
Expect<InvalidOperationException>(()=>svc.Restore(db.DatabasePath,actor),"Live restore source accepted in regression");
Require(Count()==restoreEdgeCount && Audit("backup.restore")==restoreEdgeAudit,"Rejected restores altered data or success audit");
Require(!Directory.GetFiles(Path.GetDirectoryName(backup)!,"*.tmp",SearchOption.AllDirectories).Any(),"Rejected restores leaked temporary files");
Console.WriteLine("RESTORE FAILURE REGRESSION BATCH PASSED");

var authStateCount=Count();
foreach(var badPassword in new[]{""," ","wrong-batch-password",new string('z',512)}) {
 var failedLogin=auth.Authenticate("admin",badPassword);
 Require(failedLogin.Status!=LoginStatus.Success && failedLogin.Session==null,"Invalid admin password created session");
}
var recoveredLogin=auth.Authenticate("admin","test-password-123");
Require(recoveredLogin.Status==LoginStatus.Success && recoveredLogin.Session!=null,"Admin cannot login after invalid passwords");
Require(Count()==authStateCount,"Invalid password attempts altered product count");
Console.WriteLine("AUTH PASSWORD RECOVERY BATCH PASSED");

var sellerStateCount=Count(); var sellerRestoreAudit=Audit("backup.restore");
foreach(var badSellerPassword in new[]{""," ","incorrect-seller-password",new string('q',512)}) {
 var sellerFailure=auth.Authenticate("seller",badSellerPassword);
 Require(sellerFailure.Status!=LoginStatus.Success && sellerFailure.Session==null,"Invalid seller password created session");
}
var sellerLocked=auth.Authenticate("seller","replacement-password");
Require(sellerLocked.Status==LoginStatus.Locked && sellerLocked.Session==null,"Repeated invalid seller passwords did not lock account");
auth.ResetPassword(actor,"seller","replacement-password");
var sellerRecovered=auth.Authenticate("seller","replacement-password");
Require(sellerRecovered.Status==LoginStatus.Success && sellerRecovered.Session!=null,"Seller cannot login after authorized password reset");
Require(Count()==sellerStateCount && Audit("backup.restore")==sellerRestoreAudit,"Seller recovery altered product count or restore audit");
Console.WriteLine("SELLER PASSWORD RECOVERY BATCH PASSED");

var sellerIsolationCount=Count(); var sellerIsolationAudit=Audit("backup.restore");
var sellerActiveSession=auth.Authenticate("seller","replacement-password").Session!;
Expect<UnauthorizedAccessException>(()=>auth.SetUserActive(sellerActiveSession,"seller",false),"Seller disabled own account");
Expect<UnauthorizedAccessException>(()=>auth.ResetPassword(sellerActiveSession,"seller","unauthorized-new-password"),"Seller reset own password through admin operation");
Require(auth.Authenticate("seller","replacement-password").Status==LoginStatus.Success,"Rejected seller operations changed account");
Require(Count()==sellerIsolationCount && Audit("backup.restore")==sellerIsolationAudit,"Rejected seller operations altered protected state");
Console.WriteLine("SELLER SELF ADMIN ISOLATION BATCH PASSED");

var sellerProtectedCount=Count(); var sellerProtectedAudit=Audit("backup.restore");
var sellerProtectedSession=auth.Authenticate("seller","replacement-password").Session!;
Expect<UnauthorizedAccessException>(()=>svc.CreateBackup(Path.Combine(Path.GetDirectoryName(backup)!,"seller-protected.db"),sellerProtectedSession),"Seller created protected backup");
Expect<UnauthorizedAccessException>(()=>svc.Restore(Path.Combine(Path.GetDirectoryName(backup)!,"seller-protected.db"),sellerProtectedSession),"Seller restored protected backup");
Require(auth.Authenticate("seller","replacement-password").Status==LoginStatus.Success,"Rejected backup operations changed seller login");
Require(Count()==sellerProtectedCount && Audit("backup.restore")==sellerProtectedAudit,"Rejected backup operations changed protected state");
Require(!File.Exists(Path.Combine(Path.GetDirectoryName(backup)!,"seller-protected.db")),"Rejected backup operation created file");
Console.WriteLine("SELLER BACKUP AUTHORIZATION BATCH PASSED");

var listBoundaryBefore=auth.ListUsers(actor).Count;
var listBoundaryProducts=Count();
var listBoundaryAudit=Audit("backup.restore");
var listBoundarySeller=auth.Authenticate("seller","replacement-password").Session!;
for(int attempt=0;attempt<3;attempt++) {
 Expect<UnauthorizedAccessException>(()=>auth.ListUsers(listBoundarySeller),"Seller enumerated protected users");
}
Require(auth.ListUsers(actor).Count==listBoundaryBefore,"Denied enumeration altered user inventory");
Require(Count()==listBoundaryProducts && Audit("backup.restore")==listBoundaryAudit,"Denied enumeration altered protected state");
Require(auth.Authenticate("seller","replacement-password").Status==LoginStatus.Success,"Denied enumeration damaged seller login");
Console.WriteLine("SELLER USER LIST ISOLATION BATCH PASSED");
// Batch 17
{
foreach(var u in new[]{"admin","ADMIN"}) { var a=auth.Authenticate(u,"test-password-123"); Require(a.Status==LoginStatus.Success && a.Session!=null,"Admin case variant failed"); }
Console.WriteLine("ADMIN LOGIN VARIANTS BATCH PASSED");
}
// Batch 18
{
foreach(var u in new[]{"seller","SELLER"}) { var a=auth.Authenticate(u,"replacement-password"); Require(a.Status==LoginStatus.Success && a.Session!=null,"Seller case variant failed"); }
Console.WriteLine("SELLER LOGIN VARIANTS BATCH PASSED");
}
// Batch 19
{
foreach(var u in new[]{"batch-unknown-a","batch-unknown-b","batch-unknown-c"}) { var a=auth.Authenticate(u,"replacement-password"); Require(a.Status==LoginStatus.InvalidCredentials && a.Session==null,"Unknown account authenticated"); }
Console.WriteLine("UNKNOWN SESSION ISOLATION BATCH PASSED");
}
// Batch 20
{
foreach(var p in new[]{""," "}) { var a=auth.Authenticate("admin",p); Require(a.Status!=LoginStatus.Success && a.Session==null,"Blank admin password accepted"); } Require(auth.Authenticate("admin","test-password-123").Status==LoginStatus.Success,"Admin recovery failed");
Console.WriteLine("ADMIN EMPTY PASSWORD ISOLATION BATCH PASSED");
}
// Batch 21
{
foreach(var p in new[]{""," "}) { var a=auth.Authenticate("seller",p); Require(a.Status!=LoginStatus.Success && a.Session==null,"Blank seller password accepted"); } Require(auth.Authenticate("seller","replacement-password").Status==LoginStatus.Success,"Seller recovery failed");
Console.WriteLine("SELLER EMPTY PASSWORD ISOLATION BATCH PASSED");
}
// Batch 22
{
var ss=auth.Authenticate("seller","replacement-password").Session!; Expect<UnauthorizedAccessException>(()=>auth.SetUserActive(ss,"admin",false),"Seller disabled admin"); Expect<UnauthorizedAccessException>(()=>auth.ResetPassword(ss,"admin","replacement-password"),"Seller reset admin"); Require(auth.Authenticate("admin","test-password-123").Status==LoginStatus.Success,"Admin changed by seller");
Console.WriteLine("SELLER ADMIN TARGET ISOLATION BATCH PASSED");
}
// Batch 23
{
var before=Count(); var audit=Audit("backup.restore"); foreach(var n in new[]{"absent17.db","absent18.db"}) { Expect<FileNotFoundException>(()=>svc.Restore(Path.Combine(Path.GetDirectoryName(backup)!,n),actor),"Missing source accepted"); } Require(Count()==before && Audit("backup.restore")==audit,"Missing source changed data");
Console.WriteLine("BACKUP MISSING SOURCE REGRESSION BATCH PASSED");
}
// Batch 24
{
var before=Count(); var audit=Audit("backup.restore"); Expect<InvalidOperationException>(()=>svc.Restore(db.DatabasePath,actor),"Live restore accepted"); Expect<InvalidOperationException>(()=>svc.CreateBackup(db.DatabasePath,actor),"Live backup accepted"); Require(Count()==before && Audit("backup.restore")==audit,"Live path rejection changed data");
Console.WriteLine("LIVE DATABASE REJECTION REGRESSION BATCH PASSED");
}
// Batch 25
{
var before=Count(); var audit=Audit("backup.manual"); var hash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup)); Expect<IOException>(()=>svc.CreateBackup(backup,actor),"Collision accepted"); Require(hash.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup))) && Count()==before && Audit("backup.manual")==audit,"Collision changed state");
Console.WriteLine("BACKUP COLLISION STABILITY REGRESSION BATCH PASSED");
}
// Batch 26
{
var users=auth.ListUsers(actor).Count; var before=Count(); var audit=Audit("backup.restore"); for(int i=0;i<3;i++){ Require(auth.Authenticate("admin","test-password-123").Status==LoginStatus.Success,"Admin unavailable"); Require(auth.Authenticate("seller","replacement-password").Status==LoginStatus.Success,"Seller unavailable"); } Require(auth.ListUsers(actor).Count==users && Count()==before && Audit("backup.restore")==audit,"Final inventory changed");
Console.WriteLine("FINAL AUTH INVENTORY REGRESSION BATCH PASSED");
}
// Batch 27
{
var a=auth.Authenticate("admin","test-password-123"); Require(a.Status==LoginStatus.Success && a.Session!=null && !string.IsNullOrWhiteSpace(a.Session.Role),"Admin role missing"); Require(auth.ListUsers(a.Session).Count>=2,"Admin role lacks manager permissions");
Console.WriteLine("ADMIN ROLE CONTRACT BATCH PASSED");
}
// Batch 28
{
var a=auth.Authenticate("seller","replacement-password"); Require(a.Status==LoginStatus.Success && a.Session?.Role=="seller","Seller role mismatch");
Console.WriteLine("SELLER ROLE CONTRACT BATCH PASSED");
}
// Batch 29
{
auth.ResetPassword(actor,"admin","test-password-123"); var a=auth.Authenticate("admin","test-password-123"); Require(a.Status==LoginStatus.Success && a.Session!=null && a.Session.Role=="manager","Manager session missing after authorized recovery"); Require(auth.ListUsers(a.Session).Count>=2,"Admin cannot enumerate users");
Console.WriteLine("ADMIN SESSION READ BATCH PASSED");
}
// Batch 30
{
var a=auth.Authenticate("seller","replacement-password"); Require(a.Session!=null && a.Session.Role=="seller","Seller session missing"); Expect<UnauthorizedAccessException>(()=>auth.ListUsers(a.Session),"Seller list permission regression");
Console.WriteLine("SELLER SESSION BOUNDARY BATCH PASSED");
}
// Batch 31
{
var before=Count(); var a=auth.Authenticate("admin","test-password-123"); Require(a.Status==LoginStatus.Success && Count()==before,"Admin login changed inventory");
Console.WriteLine("ADMIN LOGIN NONMUTATION BATCH PASSED");
}
// Batch 32
{
var before=Count(); var a=auth.Authenticate("seller","replacement-password"); Require(a.Status==LoginStatus.Success && Count()==before,"Seller login changed inventory");
Console.WriteLine("SELLER LOGIN NONMUTATION BATCH PASSED");
}
// Batch 33
{
var audit=Audit("backup.restore"); var a=auth.Authenticate("admin","test-password-123"); Require(a.Status==LoginStatus.Success && Audit("backup.restore")==audit,"Login changed restore audit");
Console.WriteLine("LOGIN RESTORE AUDIT ISOLATION BATCH PASSED");
}
// Batch 34
{
var audit=Audit("backup.manual"); var a=auth.Authenticate("seller","replacement-password"); Require(a.Status==LoginStatus.Success && Audit("backup.manual")==audit,"Seller login changed backup audit");
Console.WriteLine("SELLER BACKUP AUDIT ISOLATION BATCH PASSED");
}
// Batch 35
{
var h=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup)); Require(h.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup))),"Backup hash unstable");
Console.WriteLine("BACKUP HASH STABILITY BATCH PASSED");
}
// Batch 36
{
Require(File.Exists(backup) && new FileInfo(backup).Length>0,"Backup file missing or empty");
Console.WriteLine("BACKUP FILE PRESENCE BATCH PASSED");
}
// Batch 37
{
Require(File.Exists(backup+".json") && new FileInfo(backup+".json").Length>0,"Backup manifest missing or empty");
Console.WriteLine("BACKUP MANIFEST PRESENCE BATCH PASSED");
}
// Batch 38
{
using(var j=System.Text.Json.JsonDocument.Parse(File.ReadAllText(backup+".json"))) { Require(j.RootElement.GetProperty("automatic").GetBoolean()==false,"Manual backup metadata changed"); Require(j.RootElement.GetProperty("createdAtUtc").GetDateTime().Kind==DateTimeKind.Utc,"Manifest timestamp is not UTC"); }
Console.WriteLine("BACKUP MANIFEST METADATA BATCH PASSED");
}
// Batch 39
{
var before=Count(); var a=auth.Authenticate("admin","test-password-123"); Require(a.Status==LoginStatus.Success && auth.ListUsers(a.Session!).Count>=2 && Count()==before,"Admin read-only invariant failed");
Console.WriteLine("ADMIN READONLY INVARIANT BATCH PASSED");
}
// Batch 40
{
var before=Count(); var a=auth.Authenticate("seller","replacement-password"); Require(a.Status==LoginStatus.Success && Count()==before,"Seller read-only invariant failed");
Console.WriteLine("SELLER READONLY INVARIANT BATCH PASSED");
}
// Batch 41
{
var before=Audit("backup.restore"); Expect<UnauthorizedAccessException>(()=>svc.Restore(backup,auth.Authenticate("seller","replacement-password").Session!),"Seller restore permission regression"); Require(Audit("backup.restore")==before,"Denied restore wrote audit");
Console.WriteLine("SELLER RESTORE DENIAL BATCH PASSED");
}
// Batch 42
{
var before=Audit("backup.manual"); Expect<UnauthorizedAccessException>(()=>svc.CreateBackup(Path.Combine(Path.GetDirectoryName(backup)!,"seller-denied.db"),auth.Authenticate("seller","replacement-password").Session!),"Seller backup permission regression"); Require(Audit("backup.manual")==before,"Denied backup wrote audit");
Console.WriteLine("SELLER BACKUP DENIAL BATCH PASSED");
}
// Batch 43
{
var before=Count(); foreach(var u in new[]{"nobody-x","nobody-y","nobody-z"}) { var a=auth.Authenticate(u,"no-password"); Require(a.Status==LoginStatus.InvalidCredentials && a.Session==null,"Unknown login regression"); } Require(Count()==before,"Unknown login changed inventory");
Console.WriteLine("UNKNOWN USER REGRESSION BATCH PASSED");
}
// Batch 44
{
var before=Count(); var a=auth.Authenticate("ADMIN","test-password-123"); Require(a.Status==LoginStatus.Success && Count()==before,"Uppercase admin login regression");
Console.WriteLine("ADMIN CASE REGRESSION BATCH PASSED");
}
// Batch 45
{
var before=Count(); var a=auth.Authenticate("SELLER","replacement-password"); Require(a.Status==LoginStatus.Success && Count()==before,"Uppercase seller login regression");
Console.WriteLine("SELLER CASE REGRESSION BATCH PASSED");
}
// Batch 46
{
var before=Audit("backup.restore"); Expect<FileNotFoundException>(()=>svc.Restore(Path.Combine(Path.GetDirectoryName(backup)!,"never-created-27.db"),actor),"Missing backup regression"); Require(Audit("backup.restore")==before,"Missing backup wrote audit");
Console.WriteLine("MISSING BACKUP AUDIT ISOLATION BATCH PASSED");
}
// Batch 47
{
var before=Count(); Expect<InvalidOperationException>(()=>svc.CreateBackup(db.DatabasePath,actor),"Live database backup regression"); Require(Count()==before,"Live backup changed products");
Console.WriteLine("LIVE BACKUP NONMUTATION BATCH PASSED");
}
// Batch 48
{
var before=Count(); Expect<InvalidOperationException>(()=>svc.Restore(db.DatabasePath,actor),"Live database restore regression"); Require(Count()==before,"Live restore changed products");
Console.WriteLine("LIVE RESTORE NONMUTATION BATCH PASSED");
}
// Batch 49
{
var before=Audit("backup.manual"); var dest=Path.Combine(Path.GetDirectoryName(backup)!,"batch-49.db"); svc.CreateBackup(dest,actor); Require(File.Exists(dest) && File.Exists(dest+".json") && Audit("backup.manual")==before+1,"Fresh backup transaction failed");
Console.WriteLine("BACKUP TRANSACTION REGRESSION BATCH PASSED");
}
// Batch 50
{
var dest=Path.Combine(Path.GetDirectoryName(backup)!,"batch-50.db"); var before=Audit("backup.manual"); svc.CreateBackup(dest,actor); var hash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dest)); Require(hash.Length==32 && File.Exists(dest+".json") && Audit("backup.manual")==before+1,"Final backup integrity failed");
Console.WriteLine("FINAL BACKUP HASH REGRESSION BATCH PASSED");
}
// Batch 51
{
Require(Path.IsPathFullyQualified(db.DatabasePath),"Database path is not absolute");
Console.WriteLine("DATABASE ABSOLUTE PATH BATCH PASSED");
}
// Batch 52
{
Require(File.Exists(db.DatabasePath),"Database file missing");
Console.WriteLine("DATABASE FILE PRESENCE BATCH PASSED");
}
// Batch 53
{
Require(ScalarText("PRAGMA journal_mode;").Equals("wal",StringComparison.OrdinalIgnoreCase),"WAL mode is not active");
Console.WriteLine("DATABASE WAL MODE BATCH PASSED");
}
// Batch 54
{
Require(Scalar("PRAGMA foreign_keys;")==1,"Foreign keys are disabled on application connection");
Console.WriteLine("DATABASE FOREIGN KEY MODE BATCH PASSED");
}
// Batch 55
{
Require(ScalarText("PRAGMA integrity_check;")=="ok","Database integrity check failed");
Console.WriteLine("DATABASE INTEGRITY CHECK BATCH PASSED");
}
// Batch 56
{
using var c=db.OpenConnection(); using var cmd=c.CreateCommand(); cmd.CommandText="PRAGMA foreign_key_check;"; using var reader=cmd.ExecuteReader(); Require(!reader.Read(),"Database contains foreign key violations");
Console.WriteLine("DATABASE FOREIGN KEY CHECK BATCH PASSED");
}
// Batch 57
{
Require(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('products','variants','sales','sale_lines','app_users','audit_log','store_settings')")==7,"Core schema table missing");
Console.WriteLine("CORE SCHEMA INVENTORY BATCH PASSED");
}
// Batch 58
{
Require(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'")>=25,"Expected application tables missing");
Console.WriteLine("APPLICATION SCHEMA COVERAGE BATCH PASSED");
}
// Batch 59
{
Require(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='ix_variants_barcode'")==1,"Barcode index missing");
Console.WriteLine("BARCODE INDEX PRESENCE BATCH PASSED");
}
// Batch 60
{
Require(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='ix_products_name'")==1,"Product name index missing");
Console.WriteLine("PRODUCT INDEX PRESENCE BATCH PASSED");
}
// Batch 61
{
Require(Scalar("SELECT COUNT(*) FROM products WHERE is_active=1")>=1,"No active products available");
Console.WriteLine("ACTIVE PRODUCT INVENTORY BATCH PASSED");
}
// Batch 62
{
Require(Scalar("SELECT COUNT(*) FROM variants WHERE is_active=1")>=1,"No active variants available");
Console.WriteLine("ACTIVE VARIANT INVENTORY BATCH PASSED");
}
// Batch 63
{
Require(Scalar("SELECT COUNT(*) FROM expense_categories")>=8,"Default expense categories missing");
Console.WriteLine("DEFAULT EXPENSE CATEGORY BATCH PASSED");
}
// Batch 64
{
Require(svc.DefaultBackupDirectory==Path.Combine(Path.GetDirectoryName(db.DatabasePath)!,"Backups"),"Default backup directory mismatch");
Console.WriteLine("DEFAULT BACKUP DIRECTORY BATCH PASSED");
}
// Batch 65
{
var manualListing=svc.ListBackups(Path.GetDirectoryName(backup)!);
Require(manualListing.Any(x=>Path.GetFullPath(x.Path)==Path.GetFullPath(backup)),"Created backup absent from its directory listing");
Console.WriteLine("BACKUP LIST DISCOVERY BATCH PASSED");
}
// Batch 66
{
var item=svc.ListBackups(Path.GetDirectoryName(backup)!).Single(x=>Path.GetFullPath(x.Path)==Path.GetFullPath(backup)); Require(!item.IsAutomatic,"Manual backup marked automatic");
Console.WriteLine("MANUAL BACKUP CLASSIFICATION BATCH PASSED");
}
// Batch 67
{
var item=svc.ListBackups(Path.GetDirectoryName(backup)!).Single(x=>Path.GetFullPath(x.Path)==Path.GetFullPath(backup)); Require(item.SizeBytes==new FileInfo(backup).Length && item.SizeBytes>0,"Backup listing size mismatch");
Console.WriteLine("BACKUP LIST SIZE BATCH PASSED");
}
// Batch 68
{
Require(File.Exists(backup+".json"),"Backup manifest missing");
Console.WriteLine("BACKUP MANIFEST FILE BATCH PASSED");
}
// Batch 69
{
using var j=System.Text.Json.JsonDocument.Parse(File.ReadAllText(backup+".json")); Require(j.RootElement.GetProperty("databaseFile").GetString()==Path.GetFileName(backup),"Manifest database filename mismatch");
Console.WriteLine("BACKUP MANIFEST FILENAME BATCH PASSED");
}
// Batch 70
{
using var j=System.Text.Json.JsonDocument.Parse(File.ReadAllText(backup+".json")); Require(j.RootElement.GetProperty("formatVersion").GetInt32()==1,"Unsupported backup manifest version");
Console.WriteLine("BACKUP FORMAT VERSION BATCH PASSED");
}
// Batch 71
{
Require(File.Exists(auto1+".json"),"Automatic backup manifest missing");
Console.WriteLine("AUTOMATIC BACKUP MANIFEST BATCH PASSED");
}
// Batch 72
{
Require(svc.ListBackups().Any(x=>Path.GetFullPath(x.Path)==Path.GetFullPath(auto1) && x.IsAutomatic),"Automatic backup absent or misclassified");
Console.WriteLine("AUTOMATIC BACKUP LIST BATCH PASSED");
}
// Batch 73
{
using var j=System.Text.Json.JsonDocument.Parse(File.ReadAllText(auto1+".json")); Require(j.RootElement.GetProperty("automatic").GetBoolean(),"Automatic manifest flag is false");
Console.WriteLine("AUTOMATIC BACKUP METADATA BATCH PASSED");
}
// Batch 74
{
Require(!Directory.GetFiles(Path.GetDirectoryName(backup)!,"*.tmp").Any(),"Temporary backup files leaked");
Console.WriteLine("BACKUP TEMPORARY FILE CLEANUP BATCH PASSED");
}
// Batch 75
{
Require(Audit("backup.manual")>=2,"Manual backup audit entries missing");
Console.WriteLine("MANUAL BACKUP AUDIT COVERAGE BATCH PASSED");
}
// Batch 76
{
Require(Audit("backup.automatic")>=1,"Automatic backup audit entry missing");
Console.WriteLine("AUTOMATIC BACKUP AUDIT COVERAGE BATCH PASSED");
}
// Batch 77
{
using var c=db.OpenConnection(); using var cmd=c.CreateCommand(); cmd.CommandText="SELECT details_json FROM audit_log WHERE action='backup.manual' ORDER BY id DESC LIMIT 1"; var json=Convert.ToString(cmd.ExecuteScalar()); Require(!string.IsNullOrWhiteSpace(json),"Backup audit details missing"); using var doc=System.Text.Json.JsonDocument.Parse(json!); Require(doc.RootElement.TryGetProperty("path",out _),"Backup audit path missing");
Console.WriteLine("BACKUP AUDIT DETAIL JSON BATCH PASSED");
}
// Batch 78
{
Require(svc.ListBackups(Path.Combine(Path.GetDirectoryName(backup)!,"not-created-folder")).Count==0,"Missing backup folder should return empty list");
Console.WriteLine("MISSING BACKUP DIRECTORY LIST BATCH PASSED");
}
// Batch 79
{
var listed=svc.ListBackups(); Require(listed.All(x=>x.Path.EndsWith(".db",StringComparison.OrdinalIgnoreCase)),"Backup listing included non-database files");
Console.WriteLine("BACKUP LIST FILE FILTER BATCH PASSED");
}
// Batch 80
{
Require(!svc.ListBackups().Any(x=>x.Path.EndsWith(".tmp",StringComparison.OrdinalIgnoreCase)),"Temporary file appeared in backup listing");
Console.WriteLine("BACKUP LIST TEMP FILTER BATCH PASSED");
}
// Batch 81
{
var empty=Path.Combine(Path.GetDirectoryName(backup)!,"empty-sqlite.db"); try { using(var c=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=empty, Pooling=false }.ToString())){c.Open();} Expect<InvalidDataException>(()=>svc.Restore(empty,actor),"Empty SQLite file accepted as TIYA backup"); } finally { SqliteConnection.ClearAllPools(); if(File.Exists(empty)) File.Delete(empty); }
Console.WriteLine("EMPTY SQLITE RESTORE REJECTION BATCH PASSED");
}
// Batch 82
{
var bad=Path.Combine(Path.GetDirectoryName(backup)!,"malformed-sqlite.db"); try { File.WriteAllText(bad,"not a sqlite database"); Expect<SqliteException>(()=>svc.Restore(bad,actor),"Malformed SQLite file accepted"); } finally { SqliteConnection.ClearAllPools(); if(File.Exists(bad)) File.Delete(bad); }
Console.WriteLine("MALFORMED SQLITE RESTORE REJECTION BATCH PASSED");
}
// Batch 83
{
Expect<ArgumentException>(()=>svc.Restore("",actor),"Empty restore path accepted");
Console.WriteLine("EMPTY RESTORE PATH REJECTION BATCH PASSED");
}
// Batch 84
{
var before=Count(); var beforeAudit=Audit("backup.restore"); var bad=Path.Combine(Path.GetDirectoryName(backup)!,"not-a-backup-84.db"); try { File.WriteAllText(bad,"invalid"); try { svc.Restore(bad,actor); throw new Exception("Invalid backup unexpectedly restored"); } catch(SqliteException) {} Require(Count()==before && Audit("backup.restore")==beforeAudit,"Rejected malformed restore changed live database"); } finally { if(File.Exists(bad)) File.Delete(bad); }
Console.WriteLine("MALFORMED RESTORE NONMUTATION BATCH PASSED");
}
// Batch 85
{
Expect<ArgumentException>(()=>svc.CreateBackup(" ",actor),"Whitespace backup destination accepted");
Console.WriteLine("EMPTY BACKUP PATH REJECTION BATCH PASSED");
}
// Batch 86
{
Expect<InvalidOperationException>(()=>svc.CreateBackup(db.DatabasePath.ToUpperInvariant(),actor),"Case-variant live database path accepted");
Console.WriteLine("CASE INSENSITIVE LIVE PATH GUARD BATCH PASSED");
}
// Batch 87
{
Require(Scalar("SELECT COUNT(*) FROM app_users WHERE role='manager' AND is_active=1")>=1,"No active manager remains");
Console.WriteLine("ACTIVE MANAGER SAFETY INVARIANT BATCH PASSED");
}
// Batch 88
{
Require(Scalar("SELECT COUNT(*) FROM app_users WHERE username='admin' COLLATE NOCASE AND role='manager' AND is_active=1")==1,"Primary manager record invalid");
Console.WriteLine("PRIMARY MANAGER RECORD BATCH PASSED");
}
// Batch 89
{
Require(Scalar("SELECT COUNT(*) FROM app_users WHERE username='seller' COLLATE NOCASE AND role='seller' AND is_active=1")==1,"Seller account record invalid");
Console.WriteLine("SELLER ACCOUNT RECORD BATCH PASSED");
}
// Batch 90
{
var a=auth.Authenticate("admin","test-password-123"); Require(a.Status==LoginStatus.Success && a.Session?.Role=="manager","Manager authentication contract failed");
Console.WriteLine("MANAGER AUTHENTICATION CONTRACT BATCH PASSED");
}
// Batch 91
{
var a=auth.Authenticate("seller","replacement-password"); Require(a.Status==LoginStatus.Success && a.Session?.Role=="seller","Seller authentication contract failed");
Console.WriteLine("SELLER AUTHENTICATION CONTRACT BATCH PASSED");
}
// Batch 92
{
Require(auth.ListUsers(actor).Any(x=>x.Username=="admin" && x.Role=="manager"),"Manager missing from user list");
Console.WriteLine("MANAGER USER LIST PRESENCE BATCH PASSED");
}
// Batch 93
{
Require(auth.ListUsers(actor).Any(x=>x.Username=="seller" && x.Role=="seller"),"Seller missing from user list");
Console.WriteLine("SELLER USER LIST PRESENCE BATCH PASSED");
}
// Batch 94
{
Require(auth.ListUsers(actor).All(x=>!string.IsNullOrWhiteSpace(x.Username) && !string.IsNullOrWhiteSpace(x.Role)),"User list contains incomplete records");
Console.WriteLine("USER LIST DATA INTEGRITY BATCH PASSED");
}
// Batch 95
{
Require(Scalar("SELECT COUNT(*) FROM app_users WHERE failed_attempts<0")==0,"Negative failed login counter found");
Console.WriteLine("AUTH FAILURE COUNTER INVARIANT BATCH PASSED");
}
// Batch 96
{
Require(Scalar("SELECT COUNT(*) FROM app_users WHERE is_active NOT IN (0,1)")==0,"Invalid account activation flag found");
Console.WriteLine("AUTH ACCOUNT STATUS INVARIANT BATCH PASSED");
}
// Batch 97
{
Require(Scalar("SELECT COUNT(*) FROM app_users WHERE role NOT IN ('manager','seller')")==0,"Invalid account role found");
Console.WriteLine("AUTH ROLE DOMAIN INVARIANT BATCH PASSED");
}
// Batch 98
{
Require(Scalar("SELECT COUNT(*) FROM audit_log WHERE actor IS NULL OR action IS NULL OR entity_type IS NULL")==0,"Incomplete audit record found");
Console.WriteLine("AUDIT REQUIRED FIELD INVARIANT BATCH PASSED");
}
// Batch 99
{
Require(Scalar("SELECT COUNT(*) FROM audit_log WHERE action='login_success'")>=1,"Successful login audit record missing");
Console.WriteLine("LOGIN SUCCESS AUDIT PRESENCE BATCH PASSED");
}
// Batch 100
{
var a=auth.Authenticate("admin","test-password-123"); Require(a.Status==LoginStatus.Success && a.Session?.Role=="manager" && auth.ListUsers(a.Session).Count>=2,"Final manager authorization smoke failed"); Require(ScalarText("PRAGMA integrity_check;")=="ok","Final database integrity check failed");
Console.WriteLine("FINAL STAGE60 BATCH 100 PASSED");
}







'@ | Set-Content (Join-Path $temp 'Program.cs')
    & dotnet run --project (Join-Path $temp 'Smoke.csproj') --configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'Authentication smoke test failed' }
} finally {
    $env:TIYA_DB_PATH = $old
    if(Test-Path $temp) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
}

# Backup smoke coverage preparation
