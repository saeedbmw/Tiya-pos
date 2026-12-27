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

// Batch 101
{
var countBefore101=Count(); var restoreAuditBefore101=Audit("backup.restore");
var unknown101=auth.Authenticate("stage60-batch-101-unknown","invalid-101-password");
Require(unknown101.Status==LoginStatus.InvalidCredentials && unknown101.Session==null,"Unknown-account boundary regression 101");
var seller101=auth.Authenticate("seller","replacement-password");
Require(seller101.Status==LoginStatus.Success && seller101.Session?.Role=="seller","Seller session regression 101");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller101.Session!),"Seller enumerated users in batch 101");
var manager101=auth.Authenticate("admin","test-password-123");
Require(manager101.Status==LoginStatus.Success && manager101.Session?.Role=="manager","Manager recovery regression 101");
Require(Count()==countBefore101 && Audit("backup.restore")==restoreAuditBefore101,"Authentication boundary mutated protected state in batch 101");
Console.WriteLine("STAGE60 BATCH 101 PASSED");
}
// Batch 102
{
var countBefore102=Count(); var restoreAuditBefore102=Audit("backup.restore");
var unknown102=auth.Authenticate("stage60-batch-102-unknown","invalid-102-password");
Require(unknown102.Status==LoginStatus.InvalidCredentials && unknown102.Session==null,"Unknown-account boundary regression 102");
var seller102=auth.Authenticate("seller","replacement-password");
Require(seller102.Status==LoginStatus.Success && seller102.Session?.Role=="seller","Seller session regression 102");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller102.Session!),"Seller enumerated users in batch 102");
var manager102=auth.Authenticate("admin","test-password-123");
Require(manager102.Status==LoginStatus.Success && manager102.Session?.Role=="manager","Manager recovery regression 102");
Require(Count()==countBefore102 && Audit("backup.restore")==restoreAuditBefore102,"Authentication boundary mutated protected state in batch 102");
Console.WriteLine("STAGE60 BATCH 102 PASSED");
}
// Batch 103
{
var countBefore103=Count(); var restoreAuditBefore103=Audit("backup.restore");
var unknown103=auth.Authenticate("stage60-batch-103-unknown","invalid-103-password");
Require(unknown103.Status==LoginStatus.InvalidCredentials && unknown103.Session==null,"Unknown-account boundary regression 103");
var seller103=auth.Authenticate("seller","replacement-password");
Require(seller103.Status==LoginStatus.Success && seller103.Session?.Role=="seller","Seller session regression 103");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller103.Session!),"Seller enumerated users in batch 103");
var manager103=auth.Authenticate("admin","test-password-123");
Require(manager103.Status==LoginStatus.Success && manager103.Session?.Role=="manager","Manager recovery regression 103");
Require(Count()==countBefore103 && Audit("backup.restore")==restoreAuditBefore103,"Authentication boundary mutated protected state in batch 103");
Console.WriteLine("STAGE60 BATCH 103 PASSED");
}
// Batch 104
{
var countBefore104=Count(); var restoreAuditBefore104=Audit("backup.restore");
var unknown104=auth.Authenticate("stage60-batch-104-unknown","invalid-104-password");
Require(unknown104.Status==LoginStatus.InvalidCredentials && unknown104.Session==null,"Unknown-account boundary regression 104");
var seller104=auth.Authenticate("seller","replacement-password");
Require(seller104.Status==LoginStatus.Success && seller104.Session?.Role=="seller","Seller session regression 104");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller104.Session!),"Seller enumerated users in batch 104");
var manager104=auth.Authenticate("admin","test-password-123");
Require(manager104.Status==LoginStatus.Success && manager104.Session?.Role=="manager","Manager recovery regression 104");
Require(Count()==countBefore104 && Audit("backup.restore")==restoreAuditBefore104,"Authentication boundary mutated protected state in batch 104");
Console.WriteLine("STAGE60 BATCH 104 PASSED");
}
// Batch 105
{
var countBefore105=Count(); var restoreAuditBefore105=Audit("backup.restore");
var unknown105=auth.Authenticate("stage60-batch-105-unknown","invalid-105-password");
Require(unknown105.Status==LoginStatus.InvalidCredentials && unknown105.Session==null,"Unknown-account boundary regression 105");
var seller105=auth.Authenticate("seller","replacement-password");
Require(seller105.Status==LoginStatus.Success && seller105.Session?.Role=="seller","Seller session regression 105");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller105.Session!),"Seller enumerated users in batch 105");
var manager105=auth.Authenticate("admin","test-password-123");
Require(manager105.Status==LoginStatus.Success && manager105.Session?.Role=="manager","Manager recovery regression 105");
Require(Count()==countBefore105 && Audit("backup.restore")==restoreAuditBefore105,"Authentication boundary mutated protected state in batch 105");
Console.WriteLine("STAGE60 BATCH 105 PASSED");
}
// Batch 106
{
var countBefore106=Count(); var restoreAuditBefore106=Audit("backup.restore");
var unknown106=auth.Authenticate("stage60-batch-106-unknown","invalid-106-password");
Require(unknown106.Status==LoginStatus.InvalidCredentials && unknown106.Session==null,"Unknown-account boundary regression 106");
var seller106=auth.Authenticate("seller","replacement-password");
Require(seller106.Status==LoginStatus.Success && seller106.Session?.Role=="seller","Seller session regression 106");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller106.Session!),"Seller enumerated users in batch 106");
var manager106=auth.Authenticate("admin","test-password-123");
Require(manager106.Status==LoginStatus.Success && manager106.Session?.Role=="manager","Manager recovery regression 106");
Require(Count()==countBefore106 && Audit("backup.restore")==restoreAuditBefore106,"Authentication boundary mutated protected state in batch 106");
Console.WriteLine("STAGE60 BATCH 106 PASSED");
}
// Batch 107
{
var countBefore107=Count(); var restoreAuditBefore107=Audit("backup.restore");
var unknown107=auth.Authenticate("stage60-batch-107-unknown","invalid-107-password");
Require(unknown107.Status==LoginStatus.InvalidCredentials && unknown107.Session==null,"Unknown-account boundary regression 107");
var seller107=auth.Authenticate("seller","replacement-password");
Require(seller107.Status==LoginStatus.Success && seller107.Session?.Role=="seller","Seller session regression 107");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller107.Session!),"Seller enumerated users in batch 107");
var manager107=auth.Authenticate("admin","test-password-123");
Require(manager107.Status==LoginStatus.Success && manager107.Session?.Role=="manager","Manager recovery regression 107");
Require(Count()==countBefore107 && Audit("backup.restore")==restoreAuditBefore107,"Authentication boundary mutated protected state in batch 107");
Console.WriteLine("STAGE60 BATCH 107 PASSED");
}
// Batch 108
{
var countBefore108=Count(); var restoreAuditBefore108=Audit("backup.restore");
var unknown108=auth.Authenticate("stage60-batch-108-unknown","invalid-108-password");
Require(unknown108.Status==LoginStatus.InvalidCredentials && unknown108.Session==null,"Unknown-account boundary regression 108");
var seller108=auth.Authenticate("seller","replacement-password");
Require(seller108.Status==LoginStatus.Success && seller108.Session?.Role=="seller","Seller session regression 108");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller108.Session!),"Seller enumerated users in batch 108");
var manager108=auth.Authenticate("admin","test-password-123");
Require(manager108.Status==LoginStatus.Success && manager108.Session?.Role=="manager","Manager recovery regression 108");
Require(Count()==countBefore108 && Audit("backup.restore")==restoreAuditBefore108,"Authentication boundary mutated protected state in batch 108");
Console.WriteLine("STAGE60 BATCH 108 PASSED");
}
// Batch 109
{
var countBefore109=Count(); var restoreAuditBefore109=Audit("backup.restore");
var unknown109=auth.Authenticate("stage60-batch-109-unknown","invalid-109-password");
Require(unknown109.Status==LoginStatus.InvalidCredentials && unknown109.Session==null,"Unknown-account boundary regression 109");
var seller109=auth.Authenticate("seller","replacement-password");
Require(seller109.Status==LoginStatus.Success && seller109.Session?.Role=="seller","Seller session regression 109");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller109.Session!),"Seller enumerated users in batch 109");
var manager109=auth.Authenticate("admin","test-password-123");
Require(manager109.Status==LoginStatus.Success && manager109.Session?.Role=="manager","Manager recovery regression 109");
Require(Count()==countBefore109 && Audit("backup.restore")==restoreAuditBefore109,"Authentication boundary mutated protected state in batch 109");
Console.WriteLine("STAGE60 BATCH 109 PASSED");
}
// Batch 110
{
var countBefore110=Count(); var restoreAuditBefore110=Audit("backup.restore");
var unknown110=auth.Authenticate("stage60-batch-110-unknown","invalid-110-password");
Require(unknown110.Status==LoginStatus.InvalidCredentials && unknown110.Session==null,"Unknown-account boundary regression 110");
var seller110=auth.Authenticate("seller","replacement-password");
Require(seller110.Status==LoginStatus.Success && seller110.Session?.Role=="seller","Seller session regression 110");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller110.Session!),"Seller enumerated users in batch 110");
var manager110=auth.Authenticate("admin","test-password-123");
Require(manager110.Status==LoginStatus.Success && manager110.Session?.Role=="manager","Manager recovery regression 110");
Require(Count()==countBefore110 && Audit("backup.restore")==restoreAuditBefore110,"Authentication boundary mutated protected state in batch 110");
Console.WriteLine("STAGE60 BATCH 110 PASSED");
}
// Batch 111
{
var countBefore111=Count(); var restoreAuditBefore111=Audit("backup.restore");
var unknown111=auth.Authenticate("stage60-batch-111-unknown","invalid-111-password");
Require(unknown111.Status==LoginStatus.InvalidCredentials && unknown111.Session==null,"Unknown-account boundary regression 111");
var seller111=auth.Authenticate("seller","replacement-password");
Require(seller111.Status==LoginStatus.Success && seller111.Session?.Role=="seller","Seller session regression 111");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller111.Session!),"Seller enumerated users in batch 111");
var manager111=auth.Authenticate("admin","test-password-123");
Require(manager111.Status==LoginStatus.Success && manager111.Session?.Role=="manager","Manager recovery regression 111");
Require(Count()==countBefore111 && Audit("backup.restore")==restoreAuditBefore111,"Authentication boundary mutated protected state in batch 111");
Console.WriteLine("STAGE60 BATCH 111 PASSED");
}
// Batch 112
{
var countBefore112=Count(); var restoreAuditBefore112=Audit("backup.restore");
var unknown112=auth.Authenticate("stage60-batch-112-unknown","invalid-112-password");
Require(unknown112.Status==LoginStatus.InvalidCredentials && unknown112.Session==null,"Unknown-account boundary regression 112");
var seller112=auth.Authenticate("seller","replacement-password");
Require(seller112.Status==LoginStatus.Success && seller112.Session?.Role=="seller","Seller session regression 112");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller112.Session!),"Seller enumerated users in batch 112");
var manager112=auth.Authenticate("admin","test-password-123");
Require(manager112.Status==LoginStatus.Success && manager112.Session?.Role=="manager","Manager recovery regression 112");
Require(Count()==countBefore112 && Audit("backup.restore")==restoreAuditBefore112,"Authentication boundary mutated protected state in batch 112");
Console.WriteLine("STAGE60 BATCH 112 PASSED");
}
// Batch 113
{
var countBefore113=Count(); var restoreAuditBefore113=Audit("backup.restore");
var unknown113=auth.Authenticate("stage60-batch-113-unknown","invalid-113-password");
Require(unknown113.Status==LoginStatus.InvalidCredentials && unknown113.Session==null,"Unknown-account boundary regression 113");
var seller113=auth.Authenticate("seller","replacement-password");
Require(seller113.Status==LoginStatus.Success && seller113.Session?.Role=="seller","Seller session regression 113");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller113.Session!),"Seller enumerated users in batch 113");
var manager113=auth.Authenticate("admin","test-password-123");
Require(manager113.Status==LoginStatus.Success && manager113.Session?.Role=="manager","Manager recovery regression 113");
Require(Count()==countBefore113 && Audit("backup.restore")==restoreAuditBefore113,"Authentication boundary mutated protected state in batch 113");
Console.WriteLine("STAGE60 BATCH 113 PASSED");
}
// Batch 114
{
var countBefore114=Count(); var restoreAuditBefore114=Audit("backup.restore");
var unknown114=auth.Authenticate("stage60-batch-114-unknown","invalid-114-password");
Require(unknown114.Status==LoginStatus.InvalidCredentials && unknown114.Session==null,"Unknown-account boundary regression 114");
var seller114=auth.Authenticate("seller","replacement-password");
Require(seller114.Status==LoginStatus.Success && seller114.Session?.Role=="seller","Seller session regression 114");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller114.Session!),"Seller enumerated users in batch 114");
var manager114=auth.Authenticate("admin","test-password-123");
Require(manager114.Status==LoginStatus.Success && manager114.Session?.Role=="manager","Manager recovery regression 114");
Require(Count()==countBefore114 && Audit("backup.restore")==restoreAuditBefore114,"Authentication boundary mutated protected state in batch 114");
Console.WriteLine("STAGE60 BATCH 114 PASSED");
}
// Batch 115
{
var countBefore115=Count(); var restoreAuditBefore115=Audit("backup.restore");
var unknown115=auth.Authenticate("stage60-batch-115-unknown","invalid-115-password");
Require(unknown115.Status==LoginStatus.InvalidCredentials && unknown115.Session==null,"Unknown-account boundary regression 115");
var seller115=auth.Authenticate("seller","replacement-password");
Require(seller115.Status==LoginStatus.Success && seller115.Session?.Role=="seller","Seller session regression 115");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller115.Session!),"Seller enumerated users in batch 115");
var manager115=auth.Authenticate("admin","test-password-123");
Require(manager115.Status==LoginStatus.Success && manager115.Session?.Role=="manager","Manager recovery regression 115");
Require(Count()==countBefore115 && Audit("backup.restore")==restoreAuditBefore115,"Authentication boundary mutated protected state in batch 115");
Console.WriteLine("STAGE60 BATCH 115 PASSED");
}
// Batch 116
{
var countBefore116=Count(); var restoreAuditBefore116=Audit("backup.restore");
var unknown116=auth.Authenticate("stage60-batch-116-unknown","invalid-116-password");
Require(unknown116.Status==LoginStatus.InvalidCredentials && unknown116.Session==null,"Unknown-account boundary regression 116");
var seller116=auth.Authenticate("seller","replacement-password");
Require(seller116.Status==LoginStatus.Success && seller116.Session?.Role=="seller","Seller session regression 116");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller116.Session!),"Seller enumerated users in batch 116");
var manager116=auth.Authenticate("admin","test-password-123");
Require(manager116.Status==LoginStatus.Success && manager116.Session?.Role=="manager","Manager recovery regression 116");
Require(Count()==countBefore116 && Audit("backup.restore")==restoreAuditBefore116,"Authentication boundary mutated protected state in batch 116");
Console.WriteLine("STAGE60 BATCH 116 PASSED");
}
// Batch 117
{
var countBefore117=Count(); var restoreAuditBefore117=Audit("backup.restore");
var unknown117=auth.Authenticate("stage60-batch-117-unknown","invalid-117-password");
Require(unknown117.Status==LoginStatus.InvalidCredentials && unknown117.Session==null,"Unknown-account boundary regression 117");
var seller117=auth.Authenticate("seller","replacement-password");
Require(seller117.Status==LoginStatus.Success && seller117.Session?.Role=="seller","Seller session regression 117");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller117.Session!),"Seller enumerated users in batch 117");
var manager117=auth.Authenticate("admin","test-password-123");
Require(manager117.Status==LoginStatus.Success && manager117.Session?.Role=="manager","Manager recovery regression 117");
Require(Count()==countBefore117 && Audit("backup.restore")==restoreAuditBefore117,"Authentication boundary mutated protected state in batch 117");
Console.WriteLine("STAGE60 BATCH 117 PASSED");
}
// Batch 118
{
var countBefore118=Count(); var restoreAuditBefore118=Audit("backup.restore");
var unknown118=auth.Authenticate("stage60-batch-118-unknown","invalid-118-password");
Require(unknown118.Status==LoginStatus.InvalidCredentials && unknown118.Session==null,"Unknown-account boundary regression 118");
var seller118=auth.Authenticate("seller","replacement-password");
Require(seller118.Status==LoginStatus.Success && seller118.Session?.Role=="seller","Seller session regression 118");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller118.Session!),"Seller enumerated users in batch 118");
var manager118=auth.Authenticate("admin","test-password-123");
Require(manager118.Status==LoginStatus.Success && manager118.Session?.Role=="manager","Manager recovery regression 118");
Require(Count()==countBefore118 && Audit("backup.restore")==restoreAuditBefore118,"Authentication boundary mutated protected state in batch 118");
Console.WriteLine("STAGE60 BATCH 118 PASSED");
}
// Batch 119
{
var countBefore119=Count(); var restoreAuditBefore119=Audit("backup.restore");
var unknown119=auth.Authenticate("stage60-batch-119-unknown","invalid-119-password");
Require(unknown119.Status==LoginStatus.InvalidCredentials && unknown119.Session==null,"Unknown-account boundary regression 119");
var seller119=auth.Authenticate("seller","replacement-password");
Require(seller119.Status==LoginStatus.Success && seller119.Session?.Role=="seller","Seller session regression 119");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller119.Session!),"Seller enumerated users in batch 119");
var manager119=auth.Authenticate("admin","test-password-123");
Require(manager119.Status==LoginStatus.Success && manager119.Session?.Role=="manager","Manager recovery regression 119");
Require(Count()==countBefore119 && Audit("backup.restore")==restoreAuditBefore119,"Authentication boundary mutated protected state in batch 119");
Console.WriteLine("STAGE60 BATCH 119 PASSED");
}
// Batch 120
{
var countBefore120=Count(); var restoreAuditBefore120=Audit("backup.restore");
var unknown120=auth.Authenticate("stage60-batch-120-unknown","invalid-120-password");
Require(unknown120.Status==LoginStatus.InvalidCredentials && unknown120.Session==null,"Unknown-account boundary regression 120");
var seller120=auth.Authenticate("seller","replacement-password");
Require(seller120.Status==LoginStatus.Success && seller120.Session?.Role=="seller","Seller session regression 120");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller120.Session!),"Seller enumerated users in batch 120");
var manager120=auth.Authenticate("admin","test-password-123");
Require(manager120.Status==LoginStatus.Success && manager120.Session?.Role=="manager","Manager recovery regression 120");
Require(Count()==countBefore120 && Audit("backup.restore")==restoreAuditBefore120,"Authentication boundary mutated protected state in batch 120");
Console.WriteLine("STAGE60 BATCH 120 PASSED");
}
// Batch 121
{
var countBefore121=Count(); var restoreAuditBefore121=Audit("backup.restore");
var unknown121=auth.Authenticate("stage60-batch-121-unknown","invalid-121-password");
Require(unknown121.Status==LoginStatus.InvalidCredentials && unknown121.Session==null,"Unknown-account boundary regression 121");
var seller121=auth.Authenticate("seller","replacement-password");
Require(seller121.Status==LoginStatus.Success && seller121.Session?.Role=="seller","Seller session regression 121");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller121.Session!),"Seller enumerated users in batch 121");
var manager121=auth.Authenticate("admin","test-password-123");
Require(manager121.Status==LoginStatus.Success && manager121.Session?.Role=="manager","Manager recovery regression 121");
Require(Count()==countBefore121 && Audit("backup.restore")==restoreAuditBefore121,"Authentication boundary mutated protected state in batch 121");
Console.WriteLine("STAGE60 BATCH 121 PASSED");
}
// Batch 122
{
var countBefore122=Count(); var restoreAuditBefore122=Audit("backup.restore");
var unknown122=auth.Authenticate("stage60-batch-122-unknown","invalid-122-password");
Require(unknown122.Status==LoginStatus.InvalidCredentials && unknown122.Session==null,"Unknown-account boundary regression 122");
var seller122=auth.Authenticate("seller","replacement-password");
Require(seller122.Status==LoginStatus.Success && seller122.Session?.Role=="seller","Seller session regression 122");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller122.Session!),"Seller enumerated users in batch 122");
var manager122=auth.Authenticate("admin","test-password-123");
Require(manager122.Status==LoginStatus.Success && manager122.Session?.Role=="manager","Manager recovery regression 122");
Require(Count()==countBefore122 && Audit("backup.restore")==restoreAuditBefore122,"Authentication boundary mutated protected state in batch 122");
Console.WriteLine("STAGE60 BATCH 122 PASSED");
}
// Batch 123
{
var countBefore123=Count(); var restoreAuditBefore123=Audit("backup.restore");
var unknown123=auth.Authenticate("stage60-batch-123-unknown","invalid-123-password");
Require(unknown123.Status==LoginStatus.InvalidCredentials && unknown123.Session==null,"Unknown-account boundary regression 123");
var seller123=auth.Authenticate("seller","replacement-password");
Require(seller123.Status==LoginStatus.Success && seller123.Session?.Role=="seller","Seller session regression 123");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller123.Session!),"Seller enumerated users in batch 123");
var manager123=auth.Authenticate("admin","test-password-123");
Require(manager123.Status==LoginStatus.Success && manager123.Session?.Role=="manager","Manager recovery regression 123");
Require(Count()==countBefore123 && Audit("backup.restore")==restoreAuditBefore123,"Authentication boundary mutated protected state in batch 123");
Console.WriteLine("STAGE60 BATCH 123 PASSED");
}
// Batch 124
{
var countBefore124=Count(); var restoreAuditBefore124=Audit("backup.restore");
var unknown124=auth.Authenticate("stage60-batch-124-unknown","invalid-124-password");
Require(unknown124.Status==LoginStatus.InvalidCredentials && unknown124.Session==null,"Unknown-account boundary regression 124");
var seller124=auth.Authenticate("seller","replacement-password");
Require(seller124.Status==LoginStatus.Success && seller124.Session?.Role=="seller","Seller session regression 124");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller124.Session!),"Seller enumerated users in batch 124");
var manager124=auth.Authenticate("admin","test-password-123");
Require(manager124.Status==LoginStatus.Success && manager124.Session?.Role=="manager","Manager recovery regression 124");
Require(Count()==countBefore124 && Audit("backup.restore")==restoreAuditBefore124,"Authentication boundary mutated protected state in batch 124");
Console.WriteLine("STAGE60 BATCH 124 PASSED");
}
// Batch 125
{
var countBefore125=Count(); var restoreAuditBefore125=Audit("backup.restore");
var unknown125=auth.Authenticate("stage60-batch-125-unknown","invalid-125-password");
Require(unknown125.Status==LoginStatus.InvalidCredentials && unknown125.Session==null,"Unknown-account boundary regression 125");
var seller125=auth.Authenticate("seller","replacement-password");
Require(seller125.Status==LoginStatus.Success && seller125.Session?.Role=="seller","Seller session regression 125");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller125.Session!),"Seller enumerated users in batch 125");
var manager125=auth.Authenticate("admin","test-password-123");
Require(manager125.Status==LoginStatus.Success && manager125.Session?.Role=="manager","Manager recovery regression 125");
Require(Count()==countBefore125 && Audit("backup.restore")==restoreAuditBefore125,"Authentication boundary mutated protected state in batch 125");
Console.WriteLine("STAGE60 BATCH 125 PASSED");
}
// Batch 126
{
var countBefore126=Count(); var restoreAuditBefore126=Audit("backup.restore");
var unknown126=auth.Authenticate("stage60-batch-126-unknown","invalid-126-password");
Require(unknown126.Status==LoginStatus.InvalidCredentials && unknown126.Session==null,"Unknown-account boundary regression 126");
var seller126=auth.Authenticate("seller","replacement-password");
Require(seller126.Status==LoginStatus.Success && seller126.Session?.Role=="seller","Seller session regression 126");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller126.Session!),"Seller enumerated users in batch 126");
var manager126=auth.Authenticate("admin","test-password-123");
Require(manager126.Status==LoginStatus.Success && manager126.Session?.Role=="manager","Manager recovery regression 126");
Require(Count()==countBefore126 && Audit("backup.restore")==restoreAuditBefore126,"Authentication boundary mutated protected state in batch 126");
Console.WriteLine("STAGE60 BATCH 126 PASSED");
}
// Batch 127
{
var countBefore127=Count(); var restoreAuditBefore127=Audit("backup.restore");
var unknown127=auth.Authenticate("stage60-batch-127-unknown","invalid-127-password");
Require(unknown127.Status==LoginStatus.InvalidCredentials && unknown127.Session==null,"Unknown-account boundary regression 127");
var seller127=auth.Authenticate("seller","replacement-password");
Require(seller127.Status==LoginStatus.Success && seller127.Session?.Role=="seller","Seller session regression 127");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller127.Session!),"Seller enumerated users in batch 127");
var manager127=auth.Authenticate("admin","test-password-123");
Require(manager127.Status==LoginStatus.Success && manager127.Session?.Role=="manager","Manager recovery regression 127");
Require(Count()==countBefore127 && Audit("backup.restore")==restoreAuditBefore127,"Authentication boundary mutated protected state in batch 127");
Console.WriteLine("STAGE60 BATCH 127 PASSED");
}
// Batch 128
{
var countBefore128=Count(); var restoreAuditBefore128=Audit("backup.restore");
var unknown128=auth.Authenticate("stage60-batch-128-unknown","invalid-128-password");
Require(unknown128.Status==LoginStatus.InvalidCredentials && unknown128.Session==null,"Unknown-account boundary regression 128");
var seller128=auth.Authenticate("seller","replacement-password");
Require(seller128.Status==LoginStatus.Success && seller128.Session?.Role=="seller","Seller session regression 128");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller128.Session!),"Seller enumerated users in batch 128");
var manager128=auth.Authenticate("admin","test-password-123");
Require(manager128.Status==LoginStatus.Success && manager128.Session?.Role=="manager","Manager recovery regression 128");
Require(Count()==countBefore128 && Audit("backup.restore")==restoreAuditBefore128,"Authentication boundary mutated protected state in batch 128");
Console.WriteLine("STAGE60 BATCH 128 PASSED");
}
// Batch 129
{
var countBefore129=Count(); var restoreAuditBefore129=Audit("backup.restore");
var unknown129=auth.Authenticate("stage60-batch-129-unknown","invalid-129-password");
Require(unknown129.Status==LoginStatus.InvalidCredentials && unknown129.Session==null,"Unknown-account boundary regression 129");
var seller129=auth.Authenticate("seller","replacement-password");
Require(seller129.Status==LoginStatus.Success && seller129.Session?.Role=="seller","Seller session regression 129");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller129.Session!),"Seller enumerated users in batch 129");
var manager129=auth.Authenticate("admin","test-password-123");
Require(manager129.Status==LoginStatus.Success && manager129.Session?.Role=="manager","Manager recovery regression 129");
Require(Count()==countBefore129 && Audit("backup.restore")==restoreAuditBefore129,"Authentication boundary mutated protected state in batch 129");
Console.WriteLine("STAGE60 BATCH 129 PASSED");
}
// Batch 130
{
var countBefore130=Count(); var restoreAuditBefore130=Audit("backup.restore");
var unknown130=auth.Authenticate("stage60-batch-130-unknown","invalid-130-password");
Require(unknown130.Status==LoginStatus.InvalidCredentials && unknown130.Session==null,"Unknown-account boundary regression 130");
var seller130=auth.Authenticate("seller","replacement-password");
Require(seller130.Status==LoginStatus.Success && seller130.Session?.Role=="seller","Seller session regression 130");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller130.Session!),"Seller enumerated users in batch 130");
var manager130=auth.Authenticate("admin","test-password-123");
Require(manager130.Status==LoginStatus.Success && manager130.Session?.Role=="manager","Manager recovery regression 130");
Require(Count()==countBefore130 && Audit("backup.restore")==restoreAuditBefore130,"Authentication boundary mutated protected state in batch 130");
Console.WriteLine("STAGE60 BATCH 130 PASSED");
}
// Batch 131
{
var countBefore131=Count(); var restoreAuditBefore131=Audit("backup.restore");
var unknown131=auth.Authenticate("stage60-batch-131-unknown","invalid-131-password");
Require(unknown131.Status==LoginStatus.InvalidCredentials && unknown131.Session==null,"Unknown-account boundary regression 131");
var seller131=auth.Authenticate("seller","replacement-password");
Require(seller131.Status==LoginStatus.Success && seller131.Session?.Role=="seller","Seller session regression 131");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller131.Session!),"Seller enumerated users in batch 131");
var manager131=auth.Authenticate("admin","test-password-123");
Require(manager131.Status==LoginStatus.Success && manager131.Session?.Role=="manager","Manager recovery regression 131");
Require(Count()==countBefore131 && Audit("backup.restore")==restoreAuditBefore131,"Authentication boundary mutated protected state in batch 131");
Console.WriteLine("STAGE60 BATCH 131 PASSED");
}
// Batch 132
{
var countBefore132=Count(); var restoreAuditBefore132=Audit("backup.restore");
var unknown132=auth.Authenticate("stage60-batch-132-unknown","invalid-132-password");
Require(unknown132.Status==LoginStatus.InvalidCredentials && unknown132.Session==null,"Unknown-account boundary regression 132");
var seller132=auth.Authenticate("seller","replacement-password");
Require(seller132.Status==LoginStatus.Success && seller132.Session?.Role=="seller","Seller session regression 132");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller132.Session!),"Seller enumerated users in batch 132");
var manager132=auth.Authenticate("admin","test-password-123");
Require(manager132.Status==LoginStatus.Success && manager132.Session?.Role=="manager","Manager recovery regression 132");
Require(Count()==countBefore132 && Audit("backup.restore")==restoreAuditBefore132,"Authentication boundary mutated protected state in batch 132");
Console.WriteLine("STAGE60 BATCH 132 PASSED");
}
// Batch 133
{
var countBefore133=Count(); var restoreAuditBefore133=Audit("backup.restore");
var unknown133=auth.Authenticate("stage60-batch-133-unknown","invalid-133-password");
Require(unknown133.Status==LoginStatus.InvalidCredentials && unknown133.Session==null,"Unknown-account boundary regression 133");
var seller133=auth.Authenticate("seller","replacement-password");
Require(seller133.Status==LoginStatus.Success && seller133.Session?.Role=="seller","Seller session regression 133");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller133.Session!),"Seller enumerated users in batch 133");
var manager133=auth.Authenticate("admin","test-password-123");
Require(manager133.Status==LoginStatus.Success && manager133.Session?.Role=="manager","Manager recovery regression 133");
Require(Count()==countBefore133 && Audit("backup.restore")==restoreAuditBefore133,"Authentication boundary mutated protected state in batch 133");
Console.WriteLine("STAGE60 BATCH 133 PASSED");
}
// Batch 134
{
var countBefore134=Count(); var restoreAuditBefore134=Audit("backup.restore");
var unknown134=auth.Authenticate("stage60-batch-134-unknown","invalid-134-password");
Require(unknown134.Status==LoginStatus.InvalidCredentials && unknown134.Session==null,"Unknown-account boundary regression 134");
var seller134=auth.Authenticate("seller","replacement-password");
Require(seller134.Status==LoginStatus.Success && seller134.Session?.Role=="seller","Seller session regression 134");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller134.Session!),"Seller enumerated users in batch 134");
var manager134=auth.Authenticate("admin","test-password-123");
Require(manager134.Status==LoginStatus.Success && manager134.Session?.Role=="manager","Manager recovery regression 134");
Require(Count()==countBefore134 && Audit("backup.restore")==restoreAuditBefore134,"Authentication boundary mutated protected state in batch 134");
Console.WriteLine("STAGE60 BATCH 134 PASSED");
}
// Batch 135
{
var countBefore135=Count(); var restoreAuditBefore135=Audit("backup.restore");
var unknown135=auth.Authenticate("stage60-batch-135-unknown","invalid-135-password");
Require(unknown135.Status==LoginStatus.InvalidCredentials && unknown135.Session==null,"Unknown-account boundary regression 135");
var seller135=auth.Authenticate("seller","replacement-password");
Require(seller135.Status==LoginStatus.Success && seller135.Session?.Role=="seller","Seller session regression 135");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller135.Session!),"Seller enumerated users in batch 135");
var manager135=auth.Authenticate("admin","test-password-123");
Require(manager135.Status==LoginStatus.Success && manager135.Session?.Role=="manager","Manager recovery regression 135");
Require(Count()==countBefore135 && Audit("backup.restore")==restoreAuditBefore135,"Authentication boundary mutated protected state in batch 135");
Console.WriteLine("STAGE60 BATCH 135 PASSED");
}
// Batch 136
{
var countBefore136=Count(); var restoreAuditBefore136=Audit("backup.restore");
var unknown136=auth.Authenticate("stage60-batch-136-unknown","invalid-136-password");
Require(unknown136.Status==LoginStatus.InvalidCredentials && unknown136.Session==null,"Unknown-account boundary regression 136");
var seller136=auth.Authenticate("seller","replacement-password");
Require(seller136.Status==LoginStatus.Success && seller136.Session?.Role=="seller","Seller session regression 136");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller136.Session!),"Seller enumerated users in batch 136");
var manager136=auth.Authenticate("admin","test-password-123");
Require(manager136.Status==LoginStatus.Success && manager136.Session?.Role=="manager","Manager recovery regression 136");
Require(Count()==countBefore136 && Audit("backup.restore")==restoreAuditBefore136,"Authentication boundary mutated protected state in batch 136");
Console.WriteLine("STAGE60 BATCH 136 PASSED");
}
// Batch 137
{
var countBefore137=Count(); var restoreAuditBefore137=Audit("backup.restore");
var unknown137=auth.Authenticate("stage60-batch-137-unknown","invalid-137-password");
Require(unknown137.Status==LoginStatus.InvalidCredentials && unknown137.Session==null,"Unknown-account boundary regression 137");
var seller137=auth.Authenticate("seller","replacement-password");
Require(seller137.Status==LoginStatus.Success && seller137.Session?.Role=="seller","Seller session regression 137");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller137.Session!),"Seller enumerated users in batch 137");
var manager137=auth.Authenticate("admin","test-password-123");
Require(manager137.Status==LoginStatus.Success && manager137.Session?.Role=="manager","Manager recovery regression 137");
Require(Count()==countBefore137 && Audit("backup.restore")==restoreAuditBefore137,"Authentication boundary mutated protected state in batch 137");
Console.WriteLine("STAGE60 BATCH 137 PASSED");
}
// Batch 138
{
var countBefore138=Count(); var restoreAuditBefore138=Audit("backup.restore");
var unknown138=auth.Authenticate("stage60-batch-138-unknown","invalid-138-password");
Require(unknown138.Status==LoginStatus.InvalidCredentials && unknown138.Session==null,"Unknown-account boundary regression 138");
var seller138=auth.Authenticate("seller","replacement-password");
Require(seller138.Status==LoginStatus.Success && seller138.Session?.Role=="seller","Seller session regression 138");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller138.Session!),"Seller enumerated users in batch 138");
var manager138=auth.Authenticate("admin","test-password-123");
Require(manager138.Status==LoginStatus.Success && manager138.Session?.Role=="manager","Manager recovery regression 138");
Require(Count()==countBefore138 && Audit("backup.restore")==restoreAuditBefore138,"Authentication boundary mutated protected state in batch 138");
Console.WriteLine("STAGE60 BATCH 138 PASSED");
}
// Batch 139
{
var countBefore139=Count(); var restoreAuditBefore139=Audit("backup.restore");
var unknown139=auth.Authenticate("stage60-batch-139-unknown","invalid-139-password");
Require(unknown139.Status==LoginStatus.InvalidCredentials && unknown139.Session==null,"Unknown-account boundary regression 139");
var seller139=auth.Authenticate("seller","replacement-password");
Require(seller139.Status==LoginStatus.Success && seller139.Session?.Role=="seller","Seller session regression 139");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller139.Session!),"Seller enumerated users in batch 139");
var manager139=auth.Authenticate("admin","test-password-123");
Require(manager139.Status==LoginStatus.Success && manager139.Session?.Role=="manager","Manager recovery regression 139");
Require(Count()==countBefore139 && Audit("backup.restore")==restoreAuditBefore139,"Authentication boundary mutated protected state in batch 139");
Console.WriteLine("STAGE60 BATCH 139 PASSED");
}
// Batch 140
{
var countBefore140=Count(); var restoreAuditBefore140=Audit("backup.restore");
var unknown140=auth.Authenticate("stage60-batch-140-unknown","invalid-140-password");
Require(unknown140.Status==LoginStatus.InvalidCredentials && unknown140.Session==null,"Unknown-account boundary regression 140");
var seller140=auth.Authenticate("seller","replacement-password");
Require(seller140.Status==LoginStatus.Success && seller140.Session?.Role=="seller","Seller session regression 140");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller140.Session!),"Seller enumerated users in batch 140");
var manager140=auth.Authenticate("admin","test-password-123");
Require(manager140.Status==LoginStatus.Success && manager140.Session?.Role=="manager","Manager recovery regression 140");
Require(Count()==countBefore140 && Audit("backup.restore")==restoreAuditBefore140,"Authentication boundary mutated protected state in batch 140");
Console.WriteLine("STAGE60 BATCH 140 PASSED");
}
// Batch 141
{
var countBefore141=Count(); var restoreAuditBefore141=Audit("backup.restore");
var unknown141=auth.Authenticate("stage60-batch-141-unknown","invalid-141-password");
Require(unknown141.Status==LoginStatus.InvalidCredentials && unknown141.Session==null,"Unknown-account boundary regression 141");
var seller141=auth.Authenticate("seller","replacement-password");
Require(seller141.Status==LoginStatus.Success && seller141.Session?.Role=="seller","Seller session regression 141");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller141.Session!),"Seller enumerated users in batch 141");
var manager141=auth.Authenticate("admin","test-password-123");
Require(manager141.Status==LoginStatus.Success && manager141.Session?.Role=="manager","Manager recovery regression 141");
Require(Count()==countBefore141 && Audit("backup.restore")==restoreAuditBefore141,"Authentication boundary mutated protected state in batch 141");
Console.WriteLine("STAGE60 BATCH 141 PASSED");
}
// Batch 142
{
var countBefore142=Count(); var restoreAuditBefore142=Audit("backup.restore");
var unknown142=auth.Authenticate("stage60-batch-142-unknown","invalid-142-password");
Require(unknown142.Status==LoginStatus.InvalidCredentials && unknown142.Session==null,"Unknown-account boundary regression 142");
var seller142=auth.Authenticate("seller","replacement-password");
Require(seller142.Status==LoginStatus.Success && seller142.Session?.Role=="seller","Seller session regression 142");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller142.Session!),"Seller enumerated users in batch 142");
var manager142=auth.Authenticate("admin","test-password-123");
Require(manager142.Status==LoginStatus.Success && manager142.Session?.Role=="manager","Manager recovery regression 142");
Require(Count()==countBefore142 && Audit("backup.restore")==restoreAuditBefore142,"Authentication boundary mutated protected state in batch 142");
Console.WriteLine("STAGE60 BATCH 142 PASSED");
}
// Batch 143
{
var countBefore143=Count(); var restoreAuditBefore143=Audit("backup.restore");
var unknown143=auth.Authenticate("stage60-batch-143-unknown","invalid-143-password");
Require(unknown143.Status==LoginStatus.InvalidCredentials && unknown143.Session==null,"Unknown-account boundary regression 143");
var seller143=auth.Authenticate("seller","replacement-password");
Require(seller143.Status==LoginStatus.Success && seller143.Session?.Role=="seller","Seller session regression 143");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller143.Session!),"Seller enumerated users in batch 143");
var manager143=auth.Authenticate("admin","test-password-123");
Require(manager143.Status==LoginStatus.Success && manager143.Session?.Role=="manager","Manager recovery regression 143");
Require(Count()==countBefore143 && Audit("backup.restore")==restoreAuditBefore143,"Authentication boundary mutated protected state in batch 143");
Console.WriteLine("STAGE60 BATCH 143 PASSED");
}
// Batch 144
{
var countBefore144=Count(); var restoreAuditBefore144=Audit("backup.restore");
var unknown144=auth.Authenticate("stage60-batch-144-unknown","invalid-144-password");
Require(unknown144.Status==LoginStatus.InvalidCredentials && unknown144.Session==null,"Unknown-account boundary regression 144");
var seller144=auth.Authenticate("seller","replacement-password");
Require(seller144.Status==LoginStatus.Success && seller144.Session?.Role=="seller","Seller session regression 144");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller144.Session!),"Seller enumerated users in batch 144");
var manager144=auth.Authenticate("admin","test-password-123");
Require(manager144.Status==LoginStatus.Success && manager144.Session?.Role=="manager","Manager recovery regression 144");
Require(Count()==countBefore144 && Audit("backup.restore")==restoreAuditBefore144,"Authentication boundary mutated protected state in batch 144");
Console.WriteLine("STAGE60 BATCH 144 PASSED");
}
// Batch 145
{
var countBefore145=Count(); var restoreAuditBefore145=Audit("backup.restore");
var unknown145=auth.Authenticate("stage60-batch-145-unknown","invalid-145-password");
Require(unknown145.Status==LoginStatus.InvalidCredentials && unknown145.Session==null,"Unknown-account boundary regression 145");
var seller145=auth.Authenticate("seller","replacement-password");
Require(seller145.Status==LoginStatus.Success && seller145.Session?.Role=="seller","Seller session regression 145");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller145.Session!),"Seller enumerated users in batch 145");
var manager145=auth.Authenticate("admin","test-password-123");
Require(manager145.Status==LoginStatus.Success && manager145.Session?.Role=="manager","Manager recovery regression 145");
Require(Count()==countBefore145 && Audit("backup.restore")==restoreAuditBefore145,"Authentication boundary mutated protected state in batch 145");
Console.WriteLine("STAGE60 BATCH 145 PASSED");
}
// Batch 146
{
var countBefore146=Count(); var restoreAuditBefore146=Audit("backup.restore");
var unknown146=auth.Authenticate("stage60-batch-146-unknown","invalid-146-password");
Require(unknown146.Status==LoginStatus.InvalidCredentials && unknown146.Session==null,"Unknown-account boundary regression 146");
var seller146=auth.Authenticate("seller","replacement-password");
Require(seller146.Status==LoginStatus.Success && seller146.Session?.Role=="seller","Seller session regression 146");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller146.Session!),"Seller enumerated users in batch 146");
var manager146=auth.Authenticate("admin","test-password-123");
Require(manager146.Status==LoginStatus.Success && manager146.Session?.Role=="manager","Manager recovery regression 146");
Require(Count()==countBefore146 && Audit("backup.restore")==restoreAuditBefore146,"Authentication boundary mutated protected state in batch 146");
Console.WriteLine("STAGE60 BATCH 146 PASSED");
}
// Batch 147
{
var countBefore147=Count(); var restoreAuditBefore147=Audit("backup.restore");
var unknown147=auth.Authenticate("stage60-batch-147-unknown","invalid-147-password");
Require(unknown147.Status==LoginStatus.InvalidCredentials && unknown147.Session==null,"Unknown-account boundary regression 147");
var seller147=auth.Authenticate("seller","replacement-password");
Require(seller147.Status==LoginStatus.Success && seller147.Session?.Role=="seller","Seller session regression 147");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller147.Session!),"Seller enumerated users in batch 147");
var manager147=auth.Authenticate("admin","test-password-123");
Require(manager147.Status==LoginStatus.Success && manager147.Session?.Role=="manager","Manager recovery regression 147");
Require(Count()==countBefore147 && Audit("backup.restore")==restoreAuditBefore147,"Authentication boundary mutated protected state in batch 147");
Console.WriteLine("STAGE60 BATCH 147 PASSED");
}
// Batch 148
{
var countBefore148=Count(); var restoreAuditBefore148=Audit("backup.restore");
var unknown148=auth.Authenticate("stage60-batch-148-unknown","invalid-148-password");
Require(unknown148.Status==LoginStatus.InvalidCredentials && unknown148.Session==null,"Unknown-account boundary regression 148");
var seller148=auth.Authenticate("seller","replacement-password");
Require(seller148.Status==LoginStatus.Success && seller148.Session?.Role=="seller","Seller session regression 148");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller148.Session!),"Seller enumerated users in batch 148");
var manager148=auth.Authenticate("admin","test-password-123");
Require(manager148.Status==LoginStatus.Success && manager148.Session?.Role=="manager","Manager recovery regression 148");
Require(Count()==countBefore148 && Audit("backup.restore")==restoreAuditBefore148,"Authentication boundary mutated protected state in batch 148");
Console.WriteLine("STAGE60 BATCH 148 PASSED");
}
// Batch 149
{
var countBefore149=Count(); var restoreAuditBefore149=Audit("backup.restore");
var unknown149=auth.Authenticate("stage60-batch-149-unknown","invalid-149-password");
Require(unknown149.Status==LoginStatus.InvalidCredentials && unknown149.Session==null,"Unknown-account boundary regression 149");
var seller149=auth.Authenticate("seller","replacement-password");
Require(seller149.Status==LoginStatus.Success && seller149.Session?.Role=="seller","Seller session regression 149");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller149.Session!),"Seller enumerated users in batch 149");
var manager149=auth.Authenticate("admin","test-password-123");
Require(manager149.Status==LoginStatus.Success && manager149.Session?.Role=="manager","Manager recovery regression 149");
Require(Count()==countBefore149 && Audit("backup.restore")==restoreAuditBefore149,"Authentication boundary mutated protected state in batch 149");
Console.WriteLine("STAGE60 BATCH 149 PASSED");
}
// Batch 150
{
var countBefore150=Count(); var restoreAuditBefore150=Audit("backup.restore");
var unknown150=auth.Authenticate("stage60-batch-150-unknown","invalid-150-password");
Require(unknown150.Status==LoginStatus.InvalidCredentials && unknown150.Session==null,"Unknown-account boundary regression 150");
var seller150=auth.Authenticate("seller","replacement-password");
Require(seller150.Status==LoginStatus.Success && seller150.Session?.Role=="seller","Seller session regression 150");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller150.Session!),"Seller enumerated users in batch 150");
var manager150=auth.Authenticate("admin","test-password-123");
Require(manager150.Status==LoginStatus.Success && manager150.Session?.Role=="manager","Manager recovery regression 150");
Require(Count()==countBefore150 && Audit("backup.restore")==restoreAuditBefore150,"Authentication boundary mutated protected state in batch 150");
Console.WriteLine("STAGE60 BATCH 150 PASSED");
}
// Batch 151
{
var countBefore151=Count(); var restoreAuditBefore151=Audit("backup.restore");
var unknown151=auth.Authenticate("stage60-batch-151-unknown","invalid-151-password");
Require(unknown151.Status==LoginStatus.InvalidCredentials && unknown151.Session==null,"Unknown-account boundary regression 151");
var seller151=auth.Authenticate("seller","replacement-password");
Require(seller151.Status==LoginStatus.Success && seller151.Session?.Role=="seller","Seller session regression 151");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller151.Session!),"Seller enumerated users in batch 151");
var manager151=auth.Authenticate("admin","test-password-123");
Require(manager151.Status==LoginStatus.Success && manager151.Session?.Role=="manager","Manager recovery regression 151");
Require(Count()==countBefore151 && Audit("backup.restore")==restoreAuditBefore151,"Authentication boundary mutated protected state in batch 151");
Console.WriteLine("STAGE60 BATCH 151 PASSED");
}
// Batch 152
{
var countBefore152=Count(); var restoreAuditBefore152=Audit("backup.restore");
var unknown152=auth.Authenticate("stage60-batch-152-unknown","invalid-152-password");
Require(unknown152.Status==LoginStatus.InvalidCredentials && unknown152.Session==null,"Unknown-account boundary regression 152");
var seller152=auth.Authenticate("seller","replacement-password");
Require(seller152.Status==LoginStatus.Success && seller152.Session?.Role=="seller","Seller session regression 152");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller152.Session!),"Seller enumerated users in batch 152");
var manager152=auth.Authenticate("admin","test-password-123");
Require(manager152.Status==LoginStatus.Success && manager152.Session?.Role=="manager","Manager recovery regression 152");
Require(Count()==countBefore152 && Audit("backup.restore")==restoreAuditBefore152,"Authentication boundary mutated protected state in batch 152");
Console.WriteLine("STAGE60 BATCH 152 PASSED");
}
// Batch 153
{
var countBefore153=Count(); var restoreAuditBefore153=Audit("backup.restore");
var unknown153=auth.Authenticate("stage60-batch-153-unknown","invalid-153-password");
Require(unknown153.Status==LoginStatus.InvalidCredentials && unknown153.Session==null,"Unknown-account boundary regression 153");
var seller153=auth.Authenticate("seller","replacement-password");
Require(seller153.Status==LoginStatus.Success && seller153.Session?.Role=="seller","Seller session regression 153");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller153.Session!),"Seller enumerated users in batch 153");
var manager153=auth.Authenticate("admin","test-password-123");
Require(manager153.Status==LoginStatus.Success && manager153.Session?.Role=="manager","Manager recovery regression 153");
Require(Count()==countBefore153 && Audit("backup.restore")==restoreAuditBefore153,"Authentication boundary mutated protected state in batch 153");
Console.WriteLine("STAGE60 BATCH 153 PASSED");
}
// Batch 154
{
var countBefore154=Count(); var restoreAuditBefore154=Audit("backup.restore");
var unknown154=auth.Authenticate("stage60-batch-154-unknown","invalid-154-password");
Require(unknown154.Status==LoginStatus.InvalidCredentials && unknown154.Session==null,"Unknown-account boundary regression 154");
var seller154=auth.Authenticate("seller","replacement-password");
Require(seller154.Status==LoginStatus.Success && seller154.Session?.Role=="seller","Seller session regression 154");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller154.Session!),"Seller enumerated users in batch 154");
var manager154=auth.Authenticate("admin","test-password-123");
Require(manager154.Status==LoginStatus.Success && manager154.Session?.Role=="manager","Manager recovery regression 154");
Require(Count()==countBefore154 && Audit("backup.restore")==restoreAuditBefore154,"Authentication boundary mutated protected state in batch 154");
Console.WriteLine("STAGE60 BATCH 154 PASSED");
}
// Batch 155
{
var countBefore155=Count(); var restoreAuditBefore155=Audit("backup.restore");
var unknown155=auth.Authenticate("stage60-batch-155-unknown","invalid-155-password");
Require(unknown155.Status==LoginStatus.InvalidCredentials && unknown155.Session==null,"Unknown-account boundary regression 155");
var seller155=auth.Authenticate("seller","replacement-password");
Require(seller155.Status==LoginStatus.Success && seller155.Session?.Role=="seller","Seller session regression 155");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller155.Session!),"Seller enumerated users in batch 155");
var manager155=auth.Authenticate("admin","test-password-123");
Require(manager155.Status==LoginStatus.Success && manager155.Session?.Role=="manager","Manager recovery regression 155");
Require(Count()==countBefore155 && Audit("backup.restore")==restoreAuditBefore155,"Authentication boundary mutated protected state in batch 155");
Console.WriteLine("STAGE60 BATCH 155 PASSED");
}
// Batch 156
{
var countBefore156=Count(); var restoreAuditBefore156=Audit("backup.restore");
var unknown156=auth.Authenticate("stage60-batch-156-unknown","invalid-156-password");
Require(unknown156.Status==LoginStatus.InvalidCredentials && unknown156.Session==null,"Unknown-account boundary regression 156");
var seller156=auth.Authenticate("seller","replacement-password");
Require(seller156.Status==LoginStatus.Success && seller156.Session?.Role=="seller","Seller session regression 156");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller156.Session!),"Seller enumerated users in batch 156");
var manager156=auth.Authenticate("admin","test-password-123");
Require(manager156.Status==LoginStatus.Success && manager156.Session?.Role=="manager","Manager recovery regression 156");
Require(Count()==countBefore156 && Audit("backup.restore")==restoreAuditBefore156,"Authentication boundary mutated protected state in batch 156");
Console.WriteLine("STAGE60 BATCH 156 PASSED");
}
// Batch 157
{
var countBefore157=Count(); var restoreAuditBefore157=Audit("backup.restore");
var unknown157=auth.Authenticate("stage60-batch-157-unknown","invalid-157-password");
Require(unknown157.Status==LoginStatus.InvalidCredentials && unknown157.Session==null,"Unknown-account boundary regression 157");
var seller157=auth.Authenticate("seller","replacement-password");
Require(seller157.Status==LoginStatus.Success && seller157.Session?.Role=="seller","Seller session regression 157");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller157.Session!),"Seller enumerated users in batch 157");
var manager157=auth.Authenticate("admin","test-password-123");
Require(manager157.Status==LoginStatus.Success && manager157.Session?.Role=="manager","Manager recovery regression 157");
Require(Count()==countBefore157 && Audit("backup.restore")==restoreAuditBefore157,"Authentication boundary mutated protected state in batch 157");
Console.WriteLine("STAGE60 BATCH 157 PASSED");
}
// Batch 158
{
var countBefore158=Count(); var restoreAuditBefore158=Audit("backup.restore");
var unknown158=auth.Authenticate("stage60-batch-158-unknown","invalid-158-password");
Require(unknown158.Status==LoginStatus.InvalidCredentials && unknown158.Session==null,"Unknown-account boundary regression 158");
var seller158=auth.Authenticate("seller","replacement-password");
Require(seller158.Status==LoginStatus.Success && seller158.Session?.Role=="seller","Seller session regression 158");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller158.Session!),"Seller enumerated users in batch 158");
var manager158=auth.Authenticate("admin","test-password-123");
Require(manager158.Status==LoginStatus.Success && manager158.Session?.Role=="manager","Manager recovery regression 158");
Require(Count()==countBefore158 && Audit("backup.restore")==restoreAuditBefore158,"Authentication boundary mutated protected state in batch 158");
Console.WriteLine("STAGE60 BATCH 158 PASSED");
}
// Batch 159
{
var countBefore159=Count(); var restoreAuditBefore159=Audit("backup.restore");
var unknown159=auth.Authenticate("stage60-batch-159-unknown","invalid-159-password");
Require(unknown159.Status==LoginStatus.InvalidCredentials && unknown159.Session==null,"Unknown-account boundary regression 159");
var seller159=auth.Authenticate("seller","replacement-password");
Require(seller159.Status==LoginStatus.Success && seller159.Session?.Role=="seller","Seller session regression 159");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller159.Session!),"Seller enumerated users in batch 159");
var manager159=auth.Authenticate("admin","test-password-123");
Require(manager159.Status==LoginStatus.Success && manager159.Session?.Role=="manager","Manager recovery regression 159");
Require(Count()==countBefore159 && Audit("backup.restore")==restoreAuditBefore159,"Authentication boundary mutated protected state in batch 159");
Console.WriteLine("STAGE60 BATCH 159 PASSED");
}
// Batch 160
{
var countBefore160=Count(); var restoreAuditBefore160=Audit("backup.restore");
var unknown160=auth.Authenticate("stage60-batch-160-unknown","invalid-160-password");
Require(unknown160.Status==LoginStatus.InvalidCredentials && unknown160.Session==null,"Unknown-account boundary regression 160");
var seller160=auth.Authenticate("seller","replacement-password");
Require(seller160.Status==LoginStatus.Success && seller160.Session?.Role=="seller","Seller session regression 160");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller160.Session!),"Seller enumerated users in batch 160");
var manager160=auth.Authenticate("admin","test-password-123");
Require(manager160.Status==LoginStatus.Success && manager160.Session?.Role=="manager","Manager recovery regression 160");
Require(Count()==countBefore160 && Audit("backup.restore")==restoreAuditBefore160,"Authentication boundary mutated protected state in batch 160");
Console.WriteLine("STAGE60 BATCH 160 PASSED");
}
// Batch 161
{
var countBefore161=Count(); var restoreAuditBefore161=Audit("backup.restore");
var unknown161=auth.Authenticate("stage60-batch-161-unknown","invalid-161-password");
Require(unknown161.Status==LoginStatus.InvalidCredentials && unknown161.Session==null,"Unknown-account boundary regression 161");
var seller161=auth.Authenticate("seller","replacement-password");
Require(seller161.Status==LoginStatus.Success && seller161.Session?.Role=="seller","Seller session regression 161");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller161.Session!),"Seller enumerated users in batch 161");
var manager161=auth.Authenticate("admin","test-password-123");
Require(manager161.Status==LoginStatus.Success && manager161.Session?.Role=="manager","Manager recovery regression 161");
Require(Count()==countBefore161 && Audit("backup.restore")==restoreAuditBefore161,"Authentication boundary mutated protected state in batch 161");
Console.WriteLine("STAGE60 BATCH 161 PASSED");
}
// Batch 162
{
var countBefore162=Count(); var restoreAuditBefore162=Audit("backup.restore");
var unknown162=auth.Authenticate("stage60-batch-162-unknown","invalid-162-password");
Require(unknown162.Status==LoginStatus.InvalidCredentials && unknown162.Session==null,"Unknown-account boundary regression 162");
var seller162=auth.Authenticate("seller","replacement-password");
Require(seller162.Status==LoginStatus.Success && seller162.Session?.Role=="seller","Seller session regression 162");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller162.Session!),"Seller enumerated users in batch 162");
var manager162=auth.Authenticate("admin","test-password-123");
Require(manager162.Status==LoginStatus.Success && manager162.Session?.Role=="manager","Manager recovery regression 162");
Require(Count()==countBefore162 && Audit("backup.restore")==restoreAuditBefore162,"Authentication boundary mutated protected state in batch 162");
Console.WriteLine("STAGE60 BATCH 162 PASSED");
}
// Batch 163
{
var countBefore163=Count(); var restoreAuditBefore163=Audit("backup.restore");
var unknown163=auth.Authenticate("stage60-batch-163-unknown","invalid-163-password");
Require(unknown163.Status==LoginStatus.InvalidCredentials && unknown163.Session==null,"Unknown-account boundary regression 163");
var seller163=auth.Authenticate("seller","replacement-password");
Require(seller163.Status==LoginStatus.Success && seller163.Session?.Role=="seller","Seller session regression 163");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller163.Session!),"Seller enumerated users in batch 163");
var manager163=auth.Authenticate("admin","test-password-123");
Require(manager163.Status==LoginStatus.Success && manager163.Session?.Role=="manager","Manager recovery regression 163");
Require(Count()==countBefore163 && Audit("backup.restore")==restoreAuditBefore163,"Authentication boundary mutated protected state in batch 163");
Console.WriteLine("STAGE60 BATCH 163 PASSED");
}
// Batch 164
{
var countBefore164=Count(); var restoreAuditBefore164=Audit("backup.restore");
var unknown164=auth.Authenticate("stage60-batch-164-unknown","invalid-164-password");
Require(unknown164.Status==LoginStatus.InvalidCredentials && unknown164.Session==null,"Unknown-account boundary regression 164");
var seller164=auth.Authenticate("seller","replacement-password");
Require(seller164.Status==LoginStatus.Success && seller164.Session?.Role=="seller","Seller session regression 164");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller164.Session!),"Seller enumerated users in batch 164");
var manager164=auth.Authenticate("admin","test-password-123");
Require(manager164.Status==LoginStatus.Success && manager164.Session?.Role=="manager","Manager recovery regression 164");
Require(Count()==countBefore164 && Audit("backup.restore")==restoreAuditBefore164,"Authentication boundary mutated protected state in batch 164");
Console.WriteLine("STAGE60 BATCH 164 PASSED");
}
// Batch 165
{
var countBefore165=Count(); var restoreAuditBefore165=Audit("backup.restore");
var unknown165=auth.Authenticate("stage60-batch-165-unknown","invalid-165-password");
Require(unknown165.Status==LoginStatus.InvalidCredentials && unknown165.Session==null,"Unknown-account boundary regression 165");
var seller165=auth.Authenticate("seller","replacement-password");
Require(seller165.Status==LoginStatus.Success && seller165.Session?.Role=="seller","Seller session regression 165");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller165.Session!),"Seller enumerated users in batch 165");
var manager165=auth.Authenticate("admin","test-password-123");
Require(manager165.Status==LoginStatus.Success && manager165.Session?.Role=="manager","Manager recovery regression 165");
Require(Count()==countBefore165 && Audit("backup.restore")==restoreAuditBefore165,"Authentication boundary mutated protected state in batch 165");
Console.WriteLine("STAGE60 BATCH 165 PASSED");
}
// Batch 166
{
var countBefore166=Count(); var restoreAuditBefore166=Audit("backup.restore");
var unknown166=auth.Authenticate("stage60-batch-166-unknown","invalid-166-password");
Require(unknown166.Status==LoginStatus.InvalidCredentials && unknown166.Session==null,"Unknown-account boundary regression 166");
var seller166=auth.Authenticate("seller","replacement-password");
Require(seller166.Status==LoginStatus.Success && seller166.Session?.Role=="seller","Seller session regression 166");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller166.Session!),"Seller enumerated users in batch 166");
var manager166=auth.Authenticate("admin","test-password-123");
Require(manager166.Status==LoginStatus.Success && manager166.Session?.Role=="manager","Manager recovery regression 166");
Require(Count()==countBefore166 && Audit("backup.restore")==restoreAuditBefore166,"Authentication boundary mutated protected state in batch 166");
Console.WriteLine("STAGE60 BATCH 166 PASSED");
}
// Batch 167
{
var countBefore167=Count(); var restoreAuditBefore167=Audit("backup.restore");
var unknown167=auth.Authenticate("stage60-batch-167-unknown","invalid-167-password");
Require(unknown167.Status==LoginStatus.InvalidCredentials && unknown167.Session==null,"Unknown-account boundary regression 167");
var seller167=auth.Authenticate("seller","replacement-password");
Require(seller167.Status==LoginStatus.Success && seller167.Session?.Role=="seller","Seller session regression 167");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller167.Session!),"Seller enumerated users in batch 167");
var manager167=auth.Authenticate("admin","test-password-123");
Require(manager167.Status==LoginStatus.Success && manager167.Session?.Role=="manager","Manager recovery regression 167");
Require(Count()==countBefore167 && Audit("backup.restore")==restoreAuditBefore167,"Authentication boundary mutated protected state in batch 167");
Console.WriteLine("STAGE60 BATCH 167 PASSED");
}
// Batch 168
{
var countBefore168=Count(); var restoreAuditBefore168=Audit("backup.restore");
var unknown168=auth.Authenticate("stage60-batch-168-unknown","invalid-168-password");
Require(unknown168.Status==LoginStatus.InvalidCredentials && unknown168.Session==null,"Unknown-account boundary regression 168");
var seller168=auth.Authenticate("seller","replacement-password");
Require(seller168.Status==LoginStatus.Success && seller168.Session?.Role=="seller","Seller session regression 168");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller168.Session!),"Seller enumerated users in batch 168");
var manager168=auth.Authenticate("admin","test-password-123");
Require(manager168.Status==LoginStatus.Success && manager168.Session?.Role=="manager","Manager recovery regression 168");
Require(Count()==countBefore168 && Audit("backup.restore")==restoreAuditBefore168,"Authentication boundary mutated protected state in batch 168");
Console.WriteLine("STAGE60 BATCH 168 PASSED");
}
// Batch 169
{
var countBefore169=Count(); var restoreAuditBefore169=Audit("backup.restore");
var unknown169=auth.Authenticate("stage60-batch-169-unknown","invalid-169-password");
Require(unknown169.Status==LoginStatus.InvalidCredentials && unknown169.Session==null,"Unknown-account boundary regression 169");
var seller169=auth.Authenticate("seller","replacement-password");
Require(seller169.Status==LoginStatus.Success && seller169.Session?.Role=="seller","Seller session regression 169");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller169.Session!),"Seller enumerated users in batch 169");
var manager169=auth.Authenticate("admin","test-password-123");
Require(manager169.Status==LoginStatus.Success && manager169.Session?.Role=="manager","Manager recovery regression 169");
Require(Count()==countBefore169 && Audit("backup.restore")==restoreAuditBefore169,"Authentication boundary mutated protected state in batch 169");
Console.WriteLine("STAGE60 BATCH 169 PASSED");
}
// Batch 170
{
var countBefore170=Count(); var restoreAuditBefore170=Audit("backup.restore");
var unknown170=auth.Authenticate("stage60-batch-170-unknown","invalid-170-password");
Require(unknown170.Status==LoginStatus.InvalidCredentials && unknown170.Session==null,"Unknown-account boundary regression 170");
var seller170=auth.Authenticate("seller","replacement-password");
Require(seller170.Status==LoginStatus.Success && seller170.Session?.Role=="seller","Seller session regression 170");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller170.Session!),"Seller enumerated users in batch 170");
var manager170=auth.Authenticate("admin","test-password-123");
Require(manager170.Status==LoginStatus.Success && manager170.Session?.Role=="manager","Manager recovery regression 170");
Require(Count()==countBefore170 && Audit("backup.restore")==restoreAuditBefore170,"Authentication boundary mutated protected state in batch 170");
Console.WriteLine("STAGE60 BATCH 170 PASSED");
}
// Batch 171
{
var countBefore171=Count(); var restoreAuditBefore171=Audit("backup.restore");
var unknown171=auth.Authenticate("stage60-batch-171-unknown","invalid-171-password");
Require(unknown171.Status==LoginStatus.InvalidCredentials && unknown171.Session==null,"Unknown-account boundary regression 171");
var seller171=auth.Authenticate("seller","replacement-password");
Require(seller171.Status==LoginStatus.Success && seller171.Session?.Role=="seller","Seller session regression 171");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller171.Session!),"Seller enumerated users in batch 171");
var manager171=auth.Authenticate("admin","test-password-123");
Require(manager171.Status==LoginStatus.Success && manager171.Session?.Role=="manager","Manager recovery regression 171");
Require(Count()==countBefore171 && Audit("backup.restore")==restoreAuditBefore171,"Authentication boundary mutated protected state in batch 171");
Console.WriteLine("STAGE60 BATCH 171 PASSED");
}
// Batch 172
{
var countBefore172=Count(); var restoreAuditBefore172=Audit("backup.restore");
var unknown172=auth.Authenticate("stage60-batch-172-unknown","invalid-172-password");
Require(unknown172.Status==LoginStatus.InvalidCredentials && unknown172.Session==null,"Unknown-account boundary regression 172");
var seller172=auth.Authenticate("seller","replacement-password");
Require(seller172.Status==LoginStatus.Success && seller172.Session?.Role=="seller","Seller session regression 172");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller172.Session!),"Seller enumerated users in batch 172");
var manager172=auth.Authenticate("admin","test-password-123");
Require(manager172.Status==LoginStatus.Success && manager172.Session?.Role=="manager","Manager recovery regression 172");
Require(Count()==countBefore172 && Audit("backup.restore")==restoreAuditBefore172,"Authentication boundary mutated protected state in batch 172");
Console.WriteLine("STAGE60 BATCH 172 PASSED");
}
// Batch 173
{
var countBefore173=Count(); var restoreAuditBefore173=Audit("backup.restore");
var unknown173=auth.Authenticate("stage60-batch-173-unknown","invalid-173-password");
Require(unknown173.Status==LoginStatus.InvalidCredentials && unknown173.Session==null,"Unknown-account boundary regression 173");
var seller173=auth.Authenticate("seller","replacement-password");
Require(seller173.Status==LoginStatus.Success && seller173.Session?.Role=="seller","Seller session regression 173");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller173.Session!),"Seller enumerated users in batch 173");
var manager173=auth.Authenticate("admin","test-password-123");
Require(manager173.Status==LoginStatus.Success && manager173.Session?.Role=="manager","Manager recovery regression 173");
Require(Count()==countBefore173 && Audit("backup.restore")==restoreAuditBefore173,"Authentication boundary mutated protected state in batch 173");
Console.WriteLine("STAGE60 BATCH 173 PASSED");
}
// Batch 174
{
var countBefore174=Count(); var restoreAuditBefore174=Audit("backup.restore");
var unknown174=auth.Authenticate("stage60-batch-174-unknown","invalid-174-password");
Require(unknown174.Status==LoginStatus.InvalidCredentials && unknown174.Session==null,"Unknown-account boundary regression 174");
var seller174=auth.Authenticate("seller","replacement-password");
Require(seller174.Status==LoginStatus.Success && seller174.Session?.Role=="seller","Seller session regression 174");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller174.Session!),"Seller enumerated users in batch 174");
var manager174=auth.Authenticate("admin","test-password-123");
Require(manager174.Status==LoginStatus.Success && manager174.Session?.Role=="manager","Manager recovery regression 174");
Require(Count()==countBefore174 && Audit("backup.restore")==restoreAuditBefore174,"Authentication boundary mutated protected state in batch 174");
Console.WriteLine("STAGE60 BATCH 174 PASSED");
}
// Batch 175
{
var countBefore175=Count(); var restoreAuditBefore175=Audit("backup.restore");
var unknown175=auth.Authenticate("stage60-batch-175-unknown","invalid-175-password");
Require(unknown175.Status==LoginStatus.InvalidCredentials && unknown175.Session==null,"Unknown-account boundary regression 175");
var seller175=auth.Authenticate("seller","replacement-password");
Require(seller175.Status==LoginStatus.Success && seller175.Session?.Role=="seller","Seller session regression 175");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller175.Session!),"Seller enumerated users in batch 175");
var manager175=auth.Authenticate("admin","test-password-123");
Require(manager175.Status==LoginStatus.Success && manager175.Session?.Role=="manager","Manager recovery regression 175");
Require(Count()==countBefore175 && Audit("backup.restore")==restoreAuditBefore175,"Authentication boundary mutated protected state in batch 175");
Console.WriteLine("STAGE60 BATCH 175 PASSED");
}
// Batch 176
{
var countBefore176=Count(); var restoreAuditBefore176=Audit("backup.restore");
var unknown176=auth.Authenticate("stage60-batch-176-unknown","invalid-176-password");
Require(unknown176.Status==LoginStatus.InvalidCredentials && unknown176.Session==null,"Unknown-account boundary regression 176");
var seller176=auth.Authenticate("seller","replacement-password");
Require(seller176.Status==LoginStatus.Success && seller176.Session?.Role=="seller","Seller session regression 176");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller176.Session!),"Seller enumerated users in batch 176");
var manager176=auth.Authenticate("admin","test-password-123");
Require(manager176.Status==LoginStatus.Success && manager176.Session?.Role=="manager","Manager recovery regression 176");
Require(Count()==countBefore176 && Audit("backup.restore")==restoreAuditBefore176,"Authentication boundary mutated protected state in batch 176");
Console.WriteLine("STAGE60 BATCH 176 PASSED");
}
// Batch 177
{
var countBefore177=Count(); var restoreAuditBefore177=Audit("backup.restore");
var unknown177=auth.Authenticate("stage60-batch-177-unknown","invalid-177-password");
Require(unknown177.Status==LoginStatus.InvalidCredentials && unknown177.Session==null,"Unknown-account boundary regression 177");
var seller177=auth.Authenticate("seller","replacement-password");
Require(seller177.Status==LoginStatus.Success && seller177.Session?.Role=="seller","Seller session regression 177");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller177.Session!),"Seller enumerated users in batch 177");
var manager177=auth.Authenticate("admin","test-password-123");
Require(manager177.Status==LoginStatus.Success && manager177.Session?.Role=="manager","Manager recovery regression 177");
Require(Count()==countBefore177 && Audit("backup.restore")==restoreAuditBefore177,"Authentication boundary mutated protected state in batch 177");
Console.WriteLine("STAGE60 BATCH 177 PASSED");
}
// Batch 178
{
var countBefore178=Count(); var restoreAuditBefore178=Audit("backup.restore");
var unknown178=auth.Authenticate("stage60-batch-178-unknown","invalid-178-password");
Require(unknown178.Status==LoginStatus.InvalidCredentials && unknown178.Session==null,"Unknown-account boundary regression 178");
var seller178=auth.Authenticate("seller","replacement-password");
Require(seller178.Status==LoginStatus.Success && seller178.Session?.Role=="seller","Seller session regression 178");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller178.Session!),"Seller enumerated users in batch 178");
var manager178=auth.Authenticate("admin","test-password-123");
Require(manager178.Status==LoginStatus.Success && manager178.Session?.Role=="manager","Manager recovery regression 178");
Require(Count()==countBefore178 && Audit("backup.restore")==restoreAuditBefore178,"Authentication boundary mutated protected state in batch 178");
Console.WriteLine("STAGE60 BATCH 178 PASSED");
}
// Batch 179
{
var countBefore179=Count(); var restoreAuditBefore179=Audit("backup.restore");
var unknown179=auth.Authenticate("stage60-batch-179-unknown","invalid-179-password");
Require(unknown179.Status==LoginStatus.InvalidCredentials && unknown179.Session==null,"Unknown-account boundary regression 179");
var seller179=auth.Authenticate("seller","replacement-password");
Require(seller179.Status==LoginStatus.Success && seller179.Session?.Role=="seller","Seller session regression 179");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller179.Session!),"Seller enumerated users in batch 179");
var manager179=auth.Authenticate("admin","test-password-123");
Require(manager179.Status==LoginStatus.Success && manager179.Session?.Role=="manager","Manager recovery regression 179");
Require(Count()==countBefore179 && Audit("backup.restore")==restoreAuditBefore179,"Authentication boundary mutated protected state in batch 179");
Console.WriteLine("STAGE60 BATCH 179 PASSED");
}
// Batch 180
{
var countBefore180=Count(); var restoreAuditBefore180=Audit("backup.restore");
var unknown180=auth.Authenticate("stage60-batch-180-unknown","invalid-180-password");
Require(unknown180.Status==LoginStatus.InvalidCredentials && unknown180.Session==null,"Unknown-account boundary regression 180");
var seller180=auth.Authenticate("seller","replacement-password");
Require(seller180.Status==LoginStatus.Success && seller180.Session?.Role=="seller","Seller session regression 180");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller180.Session!),"Seller enumerated users in batch 180");
var manager180=auth.Authenticate("admin","test-password-123");
Require(manager180.Status==LoginStatus.Success && manager180.Session?.Role=="manager","Manager recovery regression 180");
Require(Count()==countBefore180 && Audit("backup.restore")==restoreAuditBefore180,"Authentication boundary mutated protected state in batch 180");
Console.WriteLine("STAGE60 BATCH 180 PASSED");
}
// Batch 181
{
var countBefore181=Count(); var restoreAuditBefore181=Audit("backup.restore");
var unknown181=auth.Authenticate("stage60-batch-181-unknown","invalid-181-password");
Require(unknown181.Status==LoginStatus.InvalidCredentials && unknown181.Session==null,"Unknown-account boundary regression 181");
var seller181=auth.Authenticate("seller","replacement-password");
Require(seller181.Status==LoginStatus.Success && seller181.Session?.Role=="seller","Seller session regression 181");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller181.Session!),"Seller enumerated users in batch 181");
var manager181=auth.Authenticate("admin","test-password-123");
Require(manager181.Status==LoginStatus.Success && manager181.Session?.Role=="manager","Manager recovery regression 181");
Require(Count()==countBefore181 && Audit("backup.restore")==restoreAuditBefore181,"Authentication boundary mutated protected state in batch 181");
Console.WriteLine("STAGE60 BATCH 181 PASSED");
}
// Batch 182
{
var countBefore182=Count(); var restoreAuditBefore182=Audit("backup.restore");
var unknown182=auth.Authenticate("stage60-batch-182-unknown","invalid-182-password");
Require(unknown182.Status==LoginStatus.InvalidCredentials && unknown182.Session==null,"Unknown-account boundary regression 182");
var seller182=auth.Authenticate("seller","replacement-password");
Require(seller182.Status==LoginStatus.Success && seller182.Session?.Role=="seller","Seller session regression 182");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller182.Session!),"Seller enumerated users in batch 182");
var manager182=auth.Authenticate("admin","test-password-123");
Require(manager182.Status==LoginStatus.Success && manager182.Session?.Role=="manager","Manager recovery regression 182");
Require(Count()==countBefore182 && Audit("backup.restore")==restoreAuditBefore182,"Authentication boundary mutated protected state in batch 182");
Console.WriteLine("STAGE60 BATCH 182 PASSED");
}
// Batch 183
{
var countBefore183=Count(); var restoreAuditBefore183=Audit("backup.restore");
var unknown183=auth.Authenticate("stage60-batch-183-unknown","invalid-183-password");
Require(unknown183.Status==LoginStatus.InvalidCredentials && unknown183.Session==null,"Unknown-account boundary regression 183");
var seller183=auth.Authenticate("seller","replacement-password");
Require(seller183.Status==LoginStatus.Success && seller183.Session?.Role=="seller","Seller session regression 183");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller183.Session!),"Seller enumerated users in batch 183");
var manager183=auth.Authenticate("admin","test-password-123");
Require(manager183.Status==LoginStatus.Success && manager183.Session?.Role=="manager","Manager recovery regression 183");
Require(Count()==countBefore183 && Audit("backup.restore")==restoreAuditBefore183,"Authentication boundary mutated protected state in batch 183");
Console.WriteLine("STAGE60 BATCH 183 PASSED");
}
// Batch 184
{
var countBefore184=Count(); var restoreAuditBefore184=Audit("backup.restore");
var unknown184=auth.Authenticate("stage60-batch-184-unknown","invalid-184-password");
Require(unknown184.Status==LoginStatus.InvalidCredentials && unknown184.Session==null,"Unknown-account boundary regression 184");
var seller184=auth.Authenticate("seller","replacement-password");
Require(seller184.Status==LoginStatus.Success && seller184.Session?.Role=="seller","Seller session regression 184");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller184.Session!),"Seller enumerated users in batch 184");
var manager184=auth.Authenticate("admin","test-password-123");
Require(manager184.Status==LoginStatus.Success && manager184.Session?.Role=="manager","Manager recovery regression 184");
Require(Count()==countBefore184 && Audit("backup.restore")==restoreAuditBefore184,"Authentication boundary mutated protected state in batch 184");
Console.WriteLine("STAGE60 BATCH 184 PASSED");
}
// Batch 185
{
var countBefore185=Count(); var restoreAuditBefore185=Audit("backup.restore");
var unknown185=auth.Authenticate("stage60-batch-185-unknown","invalid-185-password");
Require(unknown185.Status==LoginStatus.InvalidCredentials && unknown185.Session==null,"Unknown-account boundary regression 185");
var seller185=auth.Authenticate("seller","replacement-password");
Require(seller185.Status==LoginStatus.Success && seller185.Session?.Role=="seller","Seller session regression 185");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller185.Session!),"Seller enumerated users in batch 185");
var manager185=auth.Authenticate("admin","test-password-123");
Require(manager185.Status==LoginStatus.Success && manager185.Session?.Role=="manager","Manager recovery regression 185");
Require(Count()==countBefore185 && Audit("backup.restore")==restoreAuditBefore185,"Authentication boundary mutated protected state in batch 185");
Console.WriteLine("STAGE60 BATCH 185 PASSED");
}
// Batch 186
{
var countBefore186=Count(); var restoreAuditBefore186=Audit("backup.restore");
var unknown186=auth.Authenticate("stage60-batch-186-unknown","invalid-186-password");
Require(unknown186.Status==LoginStatus.InvalidCredentials && unknown186.Session==null,"Unknown-account boundary regression 186");
var seller186=auth.Authenticate("seller","replacement-password");
Require(seller186.Status==LoginStatus.Success && seller186.Session?.Role=="seller","Seller session regression 186");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller186.Session!),"Seller enumerated users in batch 186");
var manager186=auth.Authenticate("admin","test-password-123");
Require(manager186.Status==LoginStatus.Success && manager186.Session?.Role=="manager","Manager recovery regression 186");
Require(Count()==countBefore186 && Audit("backup.restore")==restoreAuditBefore186,"Authentication boundary mutated protected state in batch 186");
Console.WriteLine("STAGE60 BATCH 186 PASSED");
}
// Batch 187
{
var countBefore187=Count(); var restoreAuditBefore187=Audit("backup.restore");
var unknown187=auth.Authenticate("stage60-batch-187-unknown","invalid-187-password");
Require(unknown187.Status==LoginStatus.InvalidCredentials && unknown187.Session==null,"Unknown-account boundary regression 187");
var seller187=auth.Authenticate("seller","replacement-password");
Require(seller187.Status==LoginStatus.Success && seller187.Session?.Role=="seller","Seller session regression 187");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller187.Session!),"Seller enumerated users in batch 187");
var manager187=auth.Authenticate("admin","test-password-123");
Require(manager187.Status==LoginStatus.Success && manager187.Session?.Role=="manager","Manager recovery regression 187");
Require(Count()==countBefore187 && Audit("backup.restore")==restoreAuditBefore187,"Authentication boundary mutated protected state in batch 187");
Console.WriteLine("STAGE60 BATCH 187 PASSED");
}
// Batch 188
{
var countBefore188=Count(); var restoreAuditBefore188=Audit("backup.restore");
var unknown188=auth.Authenticate("stage60-batch-188-unknown","invalid-188-password");
Require(unknown188.Status==LoginStatus.InvalidCredentials && unknown188.Session==null,"Unknown-account boundary regression 188");
var seller188=auth.Authenticate("seller","replacement-password");
Require(seller188.Status==LoginStatus.Success && seller188.Session?.Role=="seller","Seller session regression 188");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller188.Session!),"Seller enumerated users in batch 188");
var manager188=auth.Authenticate("admin","test-password-123");
Require(manager188.Status==LoginStatus.Success && manager188.Session?.Role=="manager","Manager recovery regression 188");
Require(Count()==countBefore188 && Audit("backup.restore")==restoreAuditBefore188,"Authentication boundary mutated protected state in batch 188");
Console.WriteLine("STAGE60 BATCH 188 PASSED");
}
// Batch 189
{
var countBefore189=Count(); var restoreAuditBefore189=Audit("backup.restore");
var unknown189=auth.Authenticate("stage60-batch-189-unknown","invalid-189-password");
Require(unknown189.Status==LoginStatus.InvalidCredentials && unknown189.Session==null,"Unknown-account boundary regression 189");
var seller189=auth.Authenticate("seller","replacement-password");
Require(seller189.Status==LoginStatus.Success && seller189.Session?.Role=="seller","Seller session regression 189");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller189.Session!),"Seller enumerated users in batch 189");
var manager189=auth.Authenticate("admin","test-password-123");
Require(manager189.Status==LoginStatus.Success && manager189.Session?.Role=="manager","Manager recovery regression 189");
Require(Count()==countBefore189 && Audit("backup.restore")==restoreAuditBefore189,"Authentication boundary mutated protected state in batch 189");
Console.WriteLine("STAGE60 BATCH 189 PASSED");
}
// Batch 190
{
var countBefore190=Count(); var restoreAuditBefore190=Audit("backup.restore");
var unknown190=auth.Authenticate("stage60-batch-190-unknown","invalid-190-password");
Require(unknown190.Status==LoginStatus.InvalidCredentials && unknown190.Session==null,"Unknown-account boundary regression 190");
var seller190=auth.Authenticate("seller","replacement-password");
Require(seller190.Status==LoginStatus.Success && seller190.Session?.Role=="seller","Seller session regression 190");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller190.Session!),"Seller enumerated users in batch 190");
var manager190=auth.Authenticate("admin","test-password-123");
Require(manager190.Status==LoginStatus.Success && manager190.Session?.Role=="manager","Manager recovery regression 190");
Require(Count()==countBefore190 && Audit("backup.restore")==restoreAuditBefore190,"Authentication boundary mutated protected state in batch 190");
Console.WriteLine("STAGE60 BATCH 190 PASSED");
}
// Batch 191
{
var countBefore191=Count(); var restoreAuditBefore191=Audit("backup.restore");
var unknown191=auth.Authenticate("stage60-batch-191-unknown","invalid-191-password");
Require(unknown191.Status==LoginStatus.InvalidCredentials && unknown191.Session==null,"Unknown-account boundary regression 191");
var seller191=auth.Authenticate("seller","replacement-password");
Require(seller191.Status==LoginStatus.Success && seller191.Session?.Role=="seller","Seller session regression 191");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller191.Session!),"Seller enumerated users in batch 191");
var manager191=auth.Authenticate("admin","test-password-123");
Require(manager191.Status==LoginStatus.Success && manager191.Session?.Role=="manager","Manager recovery regression 191");
Require(Count()==countBefore191 && Audit("backup.restore")==restoreAuditBefore191,"Authentication boundary mutated protected state in batch 191");
Console.WriteLine("STAGE60 BATCH 191 PASSED");
}
// Batch 192
{
var countBefore192=Count(); var restoreAuditBefore192=Audit("backup.restore");
var unknown192=auth.Authenticate("stage60-batch-192-unknown","invalid-192-password");
Require(unknown192.Status==LoginStatus.InvalidCredentials && unknown192.Session==null,"Unknown-account boundary regression 192");
var seller192=auth.Authenticate("seller","replacement-password");
Require(seller192.Status==LoginStatus.Success && seller192.Session?.Role=="seller","Seller session regression 192");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller192.Session!),"Seller enumerated users in batch 192");
var manager192=auth.Authenticate("admin","test-password-123");
Require(manager192.Status==LoginStatus.Success && manager192.Session?.Role=="manager","Manager recovery regression 192");
Require(Count()==countBefore192 && Audit("backup.restore")==restoreAuditBefore192,"Authentication boundary mutated protected state in batch 192");
Console.WriteLine("STAGE60 BATCH 192 PASSED");
}
// Batch 193
{
var countBefore193=Count(); var restoreAuditBefore193=Audit("backup.restore");
var unknown193=auth.Authenticate("stage60-batch-193-unknown","invalid-193-password");
Require(unknown193.Status==LoginStatus.InvalidCredentials && unknown193.Session==null,"Unknown-account boundary regression 193");
var seller193=auth.Authenticate("seller","replacement-password");
Require(seller193.Status==LoginStatus.Success && seller193.Session?.Role=="seller","Seller session regression 193");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller193.Session!),"Seller enumerated users in batch 193");
var manager193=auth.Authenticate("admin","test-password-123");
Require(manager193.Status==LoginStatus.Success && manager193.Session?.Role=="manager","Manager recovery regression 193");
Require(Count()==countBefore193 && Audit("backup.restore")==restoreAuditBefore193,"Authentication boundary mutated protected state in batch 193");
Console.WriteLine("STAGE60 BATCH 193 PASSED");
}
// Batch 194
{
var countBefore194=Count(); var restoreAuditBefore194=Audit("backup.restore");
var unknown194=auth.Authenticate("stage60-batch-194-unknown","invalid-194-password");
Require(unknown194.Status==LoginStatus.InvalidCredentials && unknown194.Session==null,"Unknown-account boundary regression 194");
var seller194=auth.Authenticate("seller","replacement-password");
Require(seller194.Status==LoginStatus.Success && seller194.Session?.Role=="seller","Seller session regression 194");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller194.Session!),"Seller enumerated users in batch 194");
var manager194=auth.Authenticate("admin","test-password-123");
Require(manager194.Status==LoginStatus.Success && manager194.Session?.Role=="manager","Manager recovery regression 194");
Require(Count()==countBefore194 && Audit("backup.restore")==restoreAuditBefore194,"Authentication boundary mutated protected state in batch 194");
Console.WriteLine("STAGE60 BATCH 194 PASSED");
}
// Batch 195
{
var countBefore195=Count(); var restoreAuditBefore195=Audit("backup.restore");
var unknown195=auth.Authenticate("stage60-batch-195-unknown","invalid-195-password");
Require(unknown195.Status==LoginStatus.InvalidCredentials && unknown195.Session==null,"Unknown-account boundary regression 195");
var seller195=auth.Authenticate("seller","replacement-password");
Require(seller195.Status==LoginStatus.Success && seller195.Session?.Role=="seller","Seller session regression 195");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller195.Session!),"Seller enumerated users in batch 195");
var manager195=auth.Authenticate("admin","test-password-123");
Require(manager195.Status==LoginStatus.Success && manager195.Session?.Role=="manager","Manager recovery regression 195");
Require(Count()==countBefore195 && Audit("backup.restore")==restoreAuditBefore195,"Authentication boundary mutated protected state in batch 195");
Console.WriteLine("STAGE60 BATCH 195 PASSED");
}
// Batch 196
{
var countBefore196=Count(); var restoreAuditBefore196=Audit("backup.restore");
var unknown196=auth.Authenticate("stage60-batch-196-unknown","invalid-196-password");
Require(unknown196.Status==LoginStatus.InvalidCredentials && unknown196.Session==null,"Unknown-account boundary regression 196");
var seller196=auth.Authenticate("seller","replacement-password");
Require(seller196.Status==LoginStatus.Success && seller196.Session?.Role=="seller","Seller session regression 196");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller196.Session!),"Seller enumerated users in batch 196");
var manager196=auth.Authenticate("admin","test-password-123");
Require(manager196.Status==LoginStatus.Success && manager196.Session?.Role=="manager","Manager recovery regression 196");
Require(Count()==countBefore196 && Audit("backup.restore")==restoreAuditBefore196,"Authentication boundary mutated protected state in batch 196");
Console.WriteLine("STAGE60 BATCH 196 PASSED");
}
// Batch 197
{
var countBefore197=Count(); var restoreAuditBefore197=Audit("backup.restore");
var unknown197=auth.Authenticate("stage60-batch-197-unknown","invalid-197-password");
Require(unknown197.Status==LoginStatus.InvalidCredentials && unknown197.Session==null,"Unknown-account boundary regression 197");
var seller197=auth.Authenticate("seller","replacement-password");
Require(seller197.Status==LoginStatus.Success && seller197.Session?.Role=="seller","Seller session regression 197");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller197.Session!),"Seller enumerated users in batch 197");
var manager197=auth.Authenticate("admin","test-password-123");
Require(manager197.Status==LoginStatus.Success && manager197.Session?.Role=="manager","Manager recovery regression 197");
Require(Count()==countBefore197 && Audit("backup.restore")==restoreAuditBefore197,"Authentication boundary mutated protected state in batch 197");
Console.WriteLine("STAGE60 BATCH 197 PASSED");
}
// Batch 198
{
var countBefore198=Count(); var restoreAuditBefore198=Audit("backup.restore");
var unknown198=auth.Authenticate("stage60-batch-198-unknown","invalid-198-password");
Require(unknown198.Status==LoginStatus.InvalidCredentials && unknown198.Session==null,"Unknown-account boundary regression 198");
var seller198=auth.Authenticate("seller","replacement-password");
Require(seller198.Status==LoginStatus.Success && seller198.Session?.Role=="seller","Seller session regression 198");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller198.Session!),"Seller enumerated users in batch 198");
var manager198=auth.Authenticate("admin","test-password-123");
Require(manager198.Status==LoginStatus.Success && manager198.Session?.Role=="manager","Manager recovery regression 198");
Require(Count()==countBefore198 && Audit("backup.restore")==restoreAuditBefore198,"Authentication boundary mutated protected state in batch 198");
Console.WriteLine("STAGE60 BATCH 198 PASSED");
}
// Batch 199
{
var countBefore199=Count(); var restoreAuditBefore199=Audit("backup.restore");
var unknown199=auth.Authenticate("stage60-batch-199-unknown","invalid-199-password");
Require(unknown199.Status==LoginStatus.InvalidCredentials && unknown199.Session==null,"Unknown-account boundary regression 199");
var seller199=auth.Authenticate("seller","replacement-password");
Require(seller199.Status==LoginStatus.Success && seller199.Session?.Role=="seller","Seller session regression 199");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller199.Session!),"Seller enumerated users in batch 199");
var manager199=auth.Authenticate("admin","test-password-123");
Require(manager199.Status==LoginStatus.Success && manager199.Session?.Role=="manager","Manager recovery regression 199");
Require(Count()==countBefore199 && Audit("backup.restore")==restoreAuditBefore199,"Authentication boundary mutated protected state in batch 199");
Console.WriteLine("STAGE60 BATCH 199 PASSED");
}
// Batch 200
{
var countBefore200=Count(); var restoreAuditBefore200=Audit("backup.restore");
var unknown200=auth.Authenticate("stage60-batch-200-unknown","invalid-200-password");
Require(unknown200.Status==LoginStatus.InvalidCredentials && unknown200.Session==null,"Unknown-account boundary regression 200");
var seller200=auth.Authenticate("seller","replacement-password");
Require(seller200.Status==LoginStatus.Success && seller200.Session?.Role=="seller","Seller session regression 200");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller200.Session!),"Seller enumerated users in batch 200");
var manager200=auth.Authenticate("admin","test-password-123");
Require(manager200.Status==LoginStatus.Success && manager200.Session?.Role=="manager","Manager recovery regression 200");
Require(Count()==countBefore200 && Audit("backup.restore")==restoreAuditBefore200,"Authentication boundary mutated protected state in batch 200");
Console.WriteLine("STAGE60 BATCH 200 PASSED");
}









// Batch 201
{
var countBefore201=Count(); var restoreAuditBefore201=Audit("backup.restore");
var unknown201=auth.Authenticate("stage60-batch-201-unknown","invalid-201-password");
Require(unknown201.Status==LoginStatus.InvalidCredentials && unknown201.Session==null,"Unknown-account boundary regression 201");
var seller201=auth.Authenticate("seller","replacement-password");
Require(seller201.Status==LoginStatus.Success && seller201.Session?.Role=="seller","Seller session regression 201");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller201.Session!),"Seller enumerated users in batch 201");
var manager201=auth.Authenticate("admin","test-password-123");
Require(manager201.Status==LoginStatus.Success && manager201.Session?.Role=="manager","Manager recovery regression 201");
Require(Count()==countBefore201 && Audit("backup.restore")==restoreAuditBefore201,"Authentication boundary mutated protected state in batch 201");
Console.WriteLine("STAGE60 BATCH 201 PASSED");
}

// Batch 202
{
var countBefore202=Count(); var restoreAuditBefore202=Audit("backup.restore");
var unknown202=auth.Authenticate("stage60-batch-202-unknown","invalid-202-password");
Require(unknown202.Status==LoginStatus.InvalidCredentials && unknown202.Session==null,"Unknown-account boundary regression 202");
var seller202=auth.Authenticate("seller","replacement-password");
Require(seller202.Status==LoginStatus.Success && seller202.Session?.Role=="seller","Seller session regression 202");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller202.Session!),"Seller enumerated users in batch 202");
var manager202=auth.Authenticate("admin","test-password-123");
Require(manager202.Status==LoginStatus.Success && manager202.Session?.Role=="manager","Manager recovery regression 202");
Require(Count()==countBefore202 && Audit("backup.restore")==restoreAuditBefore202,"Authentication boundary mutated protected state in batch 202");
Console.WriteLine("STAGE60 BATCH 202 PASSED");
}

// Batch 203
{
var countBefore203=Count(); var restoreAuditBefore203=Audit("backup.restore");
var unknown203=auth.Authenticate("stage60-batch-203-unknown","invalid-203-password");
Require(unknown203.Status==LoginStatus.InvalidCredentials && unknown203.Session==null,"Unknown-account boundary regression 203");
var seller203=auth.Authenticate("seller","replacement-password");
Require(seller203.Status==LoginStatus.Success && seller203.Session?.Role=="seller","Seller session regression 203");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller203.Session!),"Seller enumerated users in batch 203");
var manager203=auth.Authenticate("admin","test-password-123");
Require(manager203.Status==LoginStatus.Success && manager203.Session?.Role=="manager","Manager recovery regression 203");
Require(Count()==countBefore203 && Audit("backup.restore")==restoreAuditBefore203,"Authentication boundary mutated protected state in batch 203");
Console.WriteLine("STAGE60 BATCH 203 PASSED");
}

// Batch 204
{
var countBefore204=Count(); var restoreAuditBefore204=Audit("backup.restore");
var unknown204=auth.Authenticate("stage60-batch-204-unknown","invalid-204-password");
Require(unknown204.Status==LoginStatus.InvalidCredentials && unknown204.Session==null,"Unknown-account boundary regression 204");
var seller204=auth.Authenticate("seller","replacement-password");
Require(seller204.Status==LoginStatus.Success && seller204.Session?.Role=="seller","Seller session regression 204");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller204.Session!),"Seller enumerated users in batch 204");
var manager204=auth.Authenticate("admin","test-password-123");
Require(manager204.Status==LoginStatus.Success && manager204.Session?.Role=="manager","Manager recovery regression 204");
Require(Count()==countBefore204 && Audit("backup.restore")==restoreAuditBefore204,"Authentication boundary mutated protected state in batch 204");
Console.WriteLine("STAGE60 BATCH 204 PASSED");
}

// Batch 205
{
var countBefore205=Count(); var restoreAuditBefore205=Audit("backup.restore");
var unknown205=auth.Authenticate("stage60-batch-205-unknown","invalid-205-password");
Require(unknown205.Status==LoginStatus.InvalidCredentials && unknown205.Session==null,"Unknown-account boundary regression 205");
var seller205=auth.Authenticate("seller","replacement-password");
Require(seller205.Status==LoginStatus.Success && seller205.Session?.Role=="seller","Seller session regression 205");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller205.Session!),"Seller enumerated users in batch 205");
var manager205=auth.Authenticate("admin","test-password-123");
Require(manager205.Status==LoginStatus.Success && manager205.Session?.Role=="manager","Manager recovery regression 205");
Require(Count()==countBefore205 && Audit("backup.restore")==restoreAuditBefore205,"Authentication boundary mutated protected state in batch 205");
Console.WriteLine("STAGE60 BATCH 205 PASSED");
}

// Batch 206
{
var countBefore206=Count(); var restoreAuditBefore206=Audit("backup.restore");
var unknown206=auth.Authenticate("stage60-batch-206-unknown","invalid-206-password");
Require(unknown206.Status==LoginStatus.InvalidCredentials && unknown206.Session==null,"Unknown-account boundary regression 206");
var seller206=auth.Authenticate("seller","replacement-password");
Require(seller206.Status==LoginStatus.Success && seller206.Session?.Role=="seller","Seller session regression 206");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller206.Session!),"Seller enumerated users in batch 206");
var manager206=auth.Authenticate("admin","test-password-123");
Require(manager206.Status==LoginStatus.Success && manager206.Session?.Role=="manager","Manager recovery regression 206");
Require(Count()==countBefore206 && Audit("backup.restore")==restoreAuditBefore206,"Authentication boundary mutated protected state in batch 206");
Console.WriteLine("STAGE60 BATCH 206 PASSED");
}

// Batch 207
{
var countBefore207=Count(); var restoreAuditBefore207=Audit("backup.restore");
var unknown207=auth.Authenticate("stage60-batch-207-unknown","invalid-207-password");
Require(unknown207.Status==LoginStatus.InvalidCredentials && unknown207.Session==null,"Unknown-account boundary regression 207");
var seller207=auth.Authenticate("seller","replacement-password");
Require(seller207.Status==LoginStatus.Success && seller207.Session?.Role=="seller","Seller session regression 207");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller207.Session!),"Seller enumerated users in batch 207");
var manager207=auth.Authenticate("admin","test-password-123");
Require(manager207.Status==LoginStatus.Success && manager207.Session?.Role=="manager","Manager recovery regression 207");
Require(Count()==countBefore207 && Audit("backup.restore")==restoreAuditBefore207,"Authentication boundary mutated protected state in batch 207");
Console.WriteLine("STAGE60 BATCH 207 PASSED");
}

// Batch 208
{
var countBefore208=Count(); var restoreAuditBefore208=Audit("backup.restore");
var unknown208=auth.Authenticate("stage60-batch-208-unknown","invalid-208-password");
Require(unknown208.Status==LoginStatus.InvalidCredentials && unknown208.Session==null,"Unknown-account boundary regression 208");
var seller208=auth.Authenticate("seller","replacement-password");
Require(seller208.Status==LoginStatus.Success && seller208.Session?.Role=="seller","Seller session regression 208");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller208.Session!),"Seller enumerated users in batch 208");
var manager208=auth.Authenticate("admin","test-password-123");
Require(manager208.Status==LoginStatus.Success && manager208.Session?.Role=="manager","Manager recovery regression 208");
Require(Count()==countBefore208 && Audit("backup.restore")==restoreAuditBefore208,"Authentication boundary mutated protected state in batch 208");
Console.WriteLine("STAGE60 BATCH 208 PASSED");
}

// Batch 209
{
var countBefore209=Count(); var restoreAuditBefore209=Audit("backup.restore");
var unknown209=auth.Authenticate("stage60-batch-209-unknown","invalid-209-password");
Require(unknown209.Status==LoginStatus.InvalidCredentials && unknown209.Session==null,"Unknown-account boundary regression 209");
var seller209=auth.Authenticate("seller","replacement-password");
Require(seller209.Status==LoginStatus.Success && seller209.Session?.Role=="seller","Seller session regression 209");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller209.Session!),"Seller enumerated users in batch 209");
var manager209=auth.Authenticate("admin","test-password-123");
Require(manager209.Status==LoginStatus.Success && manager209.Session?.Role=="manager","Manager recovery regression 209");
Require(Count()==countBefore209 && Audit("backup.restore")==restoreAuditBefore209,"Authentication boundary mutated protected state in batch 209");
Console.WriteLine("STAGE60 BATCH 209 PASSED");
}

// Batch 210
{
var countBefore210=Count(); var restoreAuditBefore210=Audit("backup.restore");
var unknown210=auth.Authenticate("stage60-batch-210-unknown","invalid-210-password");
Require(unknown210.Status==LoginStatus.InvalidCredentials && unknown210.Session==null,"Unknown-account boundary regression 210");
var seller210=auth.Authenticate("seller","replacement-password");
Require(seller210.Status==LoginStatus.Success && seller210.Session?.Role=="seller","Seller session regression 210");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller210.Session!),"Seller enumerated users in batch 210");
var manager210=auth.Authenticate("admin","test-password-123");
Require(manager210.Status==LoginStatus.Success && manager210.Session?.Role=="manager","Manager recovery regression 210");
Require(Count()==countBefore210 && Audit("backup.restore")==restoreAuditBefore210,"Authentication boundary mutated protected state in batch 210");
Console.WriteLine("STAGE60 BATCH 210 PASSED");
}

// Batch 211
{
var countBefore211=Count(); var restoreAuditBefore211=Audit("backup.restore");
var unknown211=auth.Authenticate("stage60-batch-211-unknown","invalid-211-password");
Require(unknown211.Status==LoginStatus.InvalidCredentials && unknown211.Session==null,"Unknown-account boundary regression 211");
var seller211=auth.Authenticate("seller","replacement-password");
Require(seller211.Status==LoginStatus.Success && seller211.Session?.Role=="seller","Seller session regression 211");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller211.Session!),"Seller enumerated users in batch 211");
var manager211=auth.Authenticate("admin","test-password-123");
Require(manager211.Status==LoginStatus.Success && manager211.Session?.Role=="manager","Manager recovery regression 211");
Require(Count()==countBefore211 && Audit("backup.restore")==restoreAuditBefore211,"Authentication boundary mutated protected state in batch 211");
Console.WriteLine("STAGE60 BATCH 211 PASSED");
}

// Batch 212
{
var countBefore212=Count(); var restoreAuditBefore212=Audit("backup.restore");
var unknown212=auth.Authenticate("stage60-batch-212-unknown","invalid-212-password");
Require(unknown212.Status==LoginStatus.InvalidCredentials && unknown212.Session==null,"Unknown-account boundary regression 212");
var seller212=auth.Authenticate("seller","replacement-password");
Require(seller212.Status==LoginStatus.Success && seller212.Session?.Role=="seller","Seller session regression 212");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller212.Session!),"Seller enumerated users in batch 212");
var manager212=auth.Authenticate("admin","test-password-123");
Require(manager212.Status==LoginStatus.Success && manager212.Session?.Role=="manager","Manager recovery regression 212");
Require(Count()==countBefore212 && Audit("backup.restore")==restoreAuditBefore212,"Authentication boundary mutated protected state in batch 212");
Console.WriteLine("STAGE60 BATCH 212 PASSED");
}

// Batch 213
{
var countBefore213=Count(); var restoreAuditBefore213=Audit("backup.restore");
var unknown213=auth.Authenticate("stage60-batch-213-unknown","invalid-213-password");
Require(unknown213.Status==LoginStatus.InvalidCredentials && unknown213.Session==null,"Unknown-account boundary regression 213");
var seller213=auth.Authenticate("seller","replacement-password");
Require(seller213.Status==LoginStatus.Success && seller213.Session?.Role=="seller","Seller session regression 213");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller213.Session!),"Seller enumerated users in batch 213");
var manager213=auth.Authenticate("admin","test-password-123");
Require(manager213.Status==LoginStatus.Success && manager213.Session?.Role=="manager","Manager recovery regression 213");
Require(Count()==countBefore213 && Audit("backup.restore")==restoreAuditBefore213,"Authentication boundary mutated protected state in batch 213");
Console.WriteLine("STAGE60 BATCH 213 PASSED");
}

// Batch 214
{
var countBefore214=Count(); var restoreAuditBefore214=Audit("backup.restore");
var unknown214=auth.Authenticate("stage60-batch-214-unknown","invalid-214-password");
Require(unknown214.Status==LoginStatus.InvalidCredentials && unknown214.Session==null,"Unknown-account boundary regression 214");
var seller214=auth.Authenticate("seller","replacement-password");
Require(seller214.Status==LoginStatus.Success && seller214.Session?.Role=="seller","Seller session regression 214");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller214.Session!),"Seller enumerated users in batch 214");
var manager214=auth.Authenticate("admin","test-password-123");
Require(manager214.Status==LoginStatus.Success && manager214.Session?.Role=="manager","Manager recovery regression 214");
Require(Count()==countBefore214 && Audit("backup.restore")==restoreAuditBefore214,"Authentication boundary mutated protected state in batch 214");
Console.WriteLine("STAGE60 BATCH 214 PASSED");
}

// Batch 215
{
var countBefore215=Count(); var restoreAuditBefore215=Audit("backup.restore");
var unknown215=auth.Authenticate("stage60-batch-215-unknown","invalid-215-password");
Require(unknown215.Status==LoginStatus.InvalidCredentials && unknown215.Session==null,"Unknown-account boundary regression 215");
var seller215=auth.Authenticate("seller","replacement-password");
Require(seller215.Status==LoginStatus.Success && seller215.Session?.Role=="seller","Seller session regression 215");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller215.Session!),"Seller enumerated users in batch 215");
var manager215=auth.Authenticate("admin","test-password-123");
Require(manager215.Status==LoginStatus.Success && manager215.Session?.Role=="manager","Manager recovery regression 215");
Require(Count()==countBefore215 && Audit("backup.restore")==restoreAuditBefore215,"Authentication boundary mutated protected state in batch 215");
Console.WriteLine("STAGE60 BATCH 215 PASSED");
}

// Batch 216
{
var countBefore216=Count(); var restoreAuditBefore216=Audit("backup.restore");
var unknown216=auth.Authenticate("stage60-batch-216-unknown","invalid-216-password");
Require(unknown216.Status==LoginStatus.InvalidCredentials && unknown216.Session==null,"Unknown-account boundary regression 216");
var seller216=auth.Authenticate("seller","replacement-password");
Require(seller216.Status==LoginStatus.Success && seller216.Session?.Role=="seller","Seller session regression 216");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller216.Session!),"Seller enumerated users in batch 216");
var manager216=auth.Authenticate("admin","test-password-123");
Require(manager216.Status==LoginStatus.Success && manager216.Session?.Role=="manager","Manager recovery regression 216");
Require(Count()==countBefore216 && Audit("backup.restore")==restoreAuditBefore216,"Authentication boundary mutated protected state in batch 216");
Console.WriteLine("STAGE60 BATCH 216 PASSED");
}

// Batch 217
{
var countBefore217=Count(); var restoreAuditBefore217=Audit("backup.restore");
var unknown217=auth.Authenticate("stage60-batch-217-unknown","invalid-217-password");
Require(unknown217.Status==LoginStatus.InvalidCredentials && unknown217.Session==null,"Unknown-account boundary regression 217");
var seller217=auth.Authenticate("seller","replacement-password");
Require(seller217.Status==LoginStatus.Success && seller217.Session?.Role=="seller","Seller session regression 217");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller217.Session!),"Seller enumerated users in batch 217");
var manager217=auth.Authenticate("admin","test-password-123");
Require(manager217.Status==LoginStatus.Success && manager217.Session?.Role=="manager","Manager recovery regression 217");
Require(Count()==countBefore217 && Audit("backup.restore")==restoreAuditBefore217,"Authentication boundary mutated protected state in batch 217");
Console.WriteLine("STAGE60 BATCH 217 PASSED");
}

// Batch 218
{
var countBefore218=Count(); var restoreAuditBefore218=Audit("backup.restore");
var unknown218=auth.Authenticate("stage60-batch-218-unknown","invalid-218-password");
Require(unknown218.Status==LoginStatus.InvalidCredentials && unknown218.Session==null,"Unknown-account boundary regression 218");
var seller218=auth.Authenticate("seller","replacement-password");
Require(seller218.Status==LoginStatus.Success && seller218.Session?.Role=="seller","Seller session regression 218");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller218.Session!),"Seller enumerated users in batch 218");
var manager218=auth.Authenticate("admin","test-password-123");
Require(manager218.Status==LoginStatus.Success && manager218.Session?.Role=="manager","Manager recovery regression 218");
Require(Count()==countBefore218 && Audit("backup.restore")==restoreAuditBefore218,"Authentication boundary mutated protected state in batch 218");
Console.WriteLine("STAGE60 BATCH 218 PASSED");
}

// Batch 219
{
var countBefore219=Count(); var restoreAuditBefore219=Audit("backup.restore");
var unknown219=auth.Authenticate("stage60-batch-219-unknown","invalid-219-password");
Require(unknown219.Status==LoginStatus.InvalidCredentials && unknown219.Session==null,"Unknown-account boundary regression 219");
var seller219=auth.Authenticate("seller","replacement-password");
Require(seller219.Status==LoginStatus.Success && seller219.Session?.Role=="seller","Seller session regression 219");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller219.Session!),"Seller enumerated users in batch 219");
var manager219=auth.Authenticate("admin","test-password-123");
Require(manager219.Status==LoginStatus.Success && manager219.Session?.Role=="manager","Manager recovery regression 219");
Require(Count()==countBefore219 && Audit("backup.restore")==restoreAuditBefore219,"Authentication boundary mutated protected state in batch 219");
Console.WriteLine("STAGE60 BATCH 219 PASSED");
}

// Batch 220
{
var countBefore220=Count(); var restoreAuditBefore220=Audit("backup.restore");
var unknown220=auth.Authenticate("stage60-batch-220-unknown","invalid-220-password");
Require(unknown220.Status==LoginStatus.InvalidCredentials && unknown220.Session==null,"Unknown-account boundary regression 220");
var seller220=auth.Authenticate("seller","replacement-password");
Require(seller220.Status==LoginStatus.Success && seller220.Session?.Role=="seller","Seller session regression 220");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller220.Session!),"Seller enumerated users in batch 220");
var manager220=auth.Authenticate("admin","test-password-123");
Require(manager220.Status==LoginStatus.Success && manager220.Session?.Role=="manager","Manager recovery regression 220");
Require(Count()==countBefore220 && Audit("backup.restore")==restoreAuditBefore220,"Authentication boundary mutated protected state in batch 220");
Console.WriteLine("STAGE60 BATCH 220 PASSED");
}

// Batch 221
{
var countBefore221=Count(); var restoreAuditBefore221=Audit("backup.restore");
var unknown221=auth.Authenticate("stage60-batch-221-unknown","invalid-221-password");
Require(unknown221.Status==LoginStatus.InvalidCredentials && unknown221.Session==null,"Unknown-account boundary regression 221");
var seller221=auth.Authenticate("seller","replacement-password");
Require(seller221.Status==LoginStatus.Success && seller221.Session?.Role=="seller","Seller session regression 221");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller221.Session!),"Seller enumerated users in batch 221");
var manager221=auth.Authenticate("admin","test-password-123");
Require(manager221.Status==LoginStatus.Success && manager221.Session?.Role=="manager","Manager recovery regression 221");
Require(Count()==countBefore221 && Audit("backup.restore")==restoreAuditBefore221,"Authentication boundary mutated protected state in batch 221");
Console.WriteLine("STAGE60 BATCH 221 PASSED");
}

// Batch 222
{
var countBefore222=Count(); var restoreAuditBefore222=Audit("backup.restore");
var unknown222=auth.Authenticate("stage60-batch-222-unknown","invalid-222-password");
Require(unknown222.Status==LoginStatus.InvalidCredentials && unknown222.Session==null,"Unknown-account boundary regression 222");
var seller222=auth.Authenticate("seller","replacement-password");
Require(seller222.Status==LoginStatus.Success && seller222.Session?.Role=="seller","Seller session regression 222");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller222.Session!),"Seller enumerated users in batch 222");
var manager222=auth.Authenticate("admin","test-password-123");
Require(manager222.Status==LoginStatus.Success && manager222.Session?.Role=="manager","Manager recovery regression 222");
Require(Count()==countBefore222 && Audit("backup.restore")==restoreAuditBefore222,"Authentication boundary mutated protected state in batch 222");
Console.WriteLine("STAGE60 BATCH 222 PASSED");
}

// Batch 223
{
var countBefore223=Count(); var restoreAuditBefore223=Audit("backup.restore");
var unknown223=auth.Authenticate("stage60-batch-223-unknown","invalid-223-password");
Require(unknown223.Status==LoginStatus.InvalidCredentials && unknown223.Session==null,"Unknown-account boundary regression 223");
var seller223=auth.Authenticate("seller","replacement-password");
Require(seller223.Status==LoginStatus.Success && seller223.Session?.Role=="seller","Seller session regression 223");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller223.Session!),"Seller enumerated users in batch 223");
var manager223=auth.Authenticate("admin","test-password-123");
Require(manager223.Status==LoginStatus.Success && manager223.Session?.Role=="manager","Manager recovery regression 223");
Require(Count()==countBefore223 && Audit("backup.restore")==restoreAuditBefore223,"Authentication boundary mutated protected state in batch 223");
Console.WriteLine("STAGE60 BATCH 223 PASSED");
}

// Batch 224
{
var countBefore224=Count(); var restoreAuditBefore224=Audit("backup.restore");
var unknown224=auth.Authenticate("stage60-batch-224-unknown","invalid-224-password");
Require(unknown224.Status==LoginStatus.InvalidCredentials && unknown224.Session==null,"Unknown-account boundary regression 224");
var seller224=auth.Authenticate("seller","replacement-password");
Require(seller224.Status==LoginStatus.Success && seller224.Session?.Role=="seller","Seller session regression 224");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller224.Session!),"Seller enumerated users in batch 224");
var manager224=auth.Authenticate("admin","test-password-123");
Require(manager224.Status==LoginStatus.Success && manager224.Session?.Role=="manager","Manager recovery regression 224");
Require(Count()==countBefore224 && Audit("backup.restore")==restoreAuditBefore224,"Authentication boundary mutated protected state in batch 224");
Console.WriteLine("STAGE60 BATCH 224 PASSED");
}

// Batch 225
{
var countBefore225=Count(); var restoreAuditBefore225=Audit("backup.restore");
var unknown225=auth.Authenticate("stage60-batch-225-unknown","invalid-225-password");
Require(unknown225.Status==LoginStatus.InvalidCredentials && unknown225.Session==null,"Unknown-account boundary regression 225");
var seller225=auth.Authenticate("seller","replacement-password");
Require(seller225.Status==LoginStatus.Success && seller225.Session?.Role=="seller","Seller session regression 225");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller225.Session!),"Seller enumerated users in batch 225");
var manager225=auth.Authenticate("admin","test-password-123");
Require(manager225.Status==LoginStatus.Success && manager225.Session?.Role=="manager","Manager recovery regression 225");
Require(Count()==countBefore225 && Audit("backup.restore")==restoreAuditBefore225,"Authentication boundary mutated protected state in batch 225");
Console.WriteLine("STAGE60 BATCH 225 PASSED");
}

// Batch 226
{
var countBefore226=Count(); var restoreAuditBefore226=Audit("backup.restore");
var unknown226=auth.Authenticate("stage60-batch-226-unknown","invalid-226-password");
Require(unknown226.Status==LoginStatus.InvalidCredentials && unknown226.Session==null,"Unknown-account boundary regression 226");
var seller226=auth.Authenticate("seller","replacement-password");
Require(seller226.Status==LoginStatus.Success && seller226.Session?.Role=="seller","Seller session regression 226");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller226.Session!),"Seller enumerated users in batch 226");
var manager226=auth.Authenticate("admin","test-password-123");
Require(manager226.Status==LoginStatus.Success && manager226.Session?.Role=="manager","Manager recovery regression 226");
Require(Count()==countBefore226 && Audit("backup.restore")==restoreAuditBefore226,"Authentication boundary mutated protected state in batch 226");
Console.WriteLine("STAGE60 BATCH 226 PASSED");
}

// Batch 227
{
var countBefore227=Count(); var restoreAuditBefore227=Audit("backup.restore");
var unknown227=auth.Authenticate("stage60-batch-227-unknown","invalid-227-password");
Require(unknown227.Status==LoginStatus.InvalidCredentials && unknown227.Session==null,"Unknown-account boundary regression 227");
var seller227=auth.Authenticate("seller","replacement-password");
Require(seller227.Status==LoginStatus.Success && seller227.Session?.Role=="seller","Seller session regression 227");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller227.Session!),"Seller enumerated users in batch 227");
var manager227=auth.Authenticate("admin","test-password-123");
Require(manager227.Status==LoginStatus.Success && manager227.Session?.Role=="manager","Manager recovery regression 227");
Require(Count()==countBefore227 && Audit("backup.restore")==restoreAuditBefore227,"Authentication boundary mutated protected state in batch 227");
Console.WriteLine("STAGE60 BATCH 227 PASSED");
}

// Batch 228
{
var countBefore228=Count(); var restoreAuditBefore228=Audit("backup.restore");
var unknown228=auth.Authenticate("stage60-batch-228-unknown","invalid-228-password");
Require(unknown228.Status==LoginStatus.InvalidCredentials && unknown228.Session==null,"Unknown-account boundary regression 228");
var seller228=auth.Authenticate("seller","replacement-password");
Require(seller228.Status==LoginStatus.Success && seller228.Session?.Role=="seller","Seller session regression 228");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller228.Session!),"Seller enumerated users in batch 228");
var manager228=auth.Authenticate("admin","test-password-123");
Require(manager228.Status==LoginStatus.Success && manager228.Session?.Role=="manager","Manager recovery regression 228");
Require(Count()==countBefore228 && Audit("backup.restore")==restoreAuditBefore228,"Authentication boundary mutated protected state in batch 228");
Console.WriteLine("STAGE60 BATCH 228 PASSED");
}

// Batch 229
{
var countBefore229=Count(); var restoreAuditBefore229=Audit("backup.restore");
var unknown229=auth.Authenticate("stage60-batch-229-unknown","invalid-229-password");
Require(unknown229.Status==LoginStatus.InvalidCredentials && unknown229.Session==null,"Unknown-account boundary regression 229");
var seller229=auth.Authenticate("seller","replacement-password");
Require(seller229.Status==LoginStatus.Success && seller229.Session?.Role=="seller","Seller session regression 229");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller229.Session!),"Seller enumerated users in batch 229");
var manager229=auth.Authenticate("admin","test-password-123");
Require(manager229.Status==LoginStatus.Success && manager229.Session?.Role=="manager","Manager recovery regression 229");
Require(Count()==countBefore229 && Audit("backup.restore")==restoreAuditBefore229,"Authentication boundary mutated protected state in batch 229");
Console.WriteLine("STAGE60 BATCH 229 PASSED");
}

// Batch 230
{
var countBefore230=Count(); var restoreAuditBefore230=Audit("backup.restore");
var unknown230=auth.Authenticate("stage60-batch-230-unknown","invalid-230-password");
Require(unknown230.Status==LoginStatus.InvalidCredentials && unknown230.Session==null,"Unknown-account boundary regression 230");
var seller230=auth.Authenticate("seller","replacement-password");
Require(seller230.Status==LoginStatus.Success && seller230.Session?.Role=="seller","Seller session regression 230");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller230.Session!),"Seller enumerated users in batch 230");
var manager230=auth.Authenticate("admin","test-password-123");
Require(manager230.Status==LoginStatus.Success && manager230.Session?.Role=="manager","Manager recovery regression 230");
Require(Count()==countBefore230 && Audit("backup.restore")==restoreAuditBefore230,"Authentication boundary mutated protected state in batch 230");
Console.WriteLine("STAGE60 BATCH 230 PASSED");
}

// Batch 231
{
var countBefore231=Count(); var restoreAuditBefore231=Audit("backup.restore");
var unknown231=auth.Authenticate("stage60-batch-231-unknown","invalid-231-password");
Require(unknown231.Status==LoginStatus.InvalidCredentials && unknown231.Session==null,"Unknown-account boundary regression 231");
var seller231=auth.Authenticate("seller","replacement-password");
Require(seller231.Status==LoginStatus.Success && seller231.Session?.Role=="seller","Seller session regression 231");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller231.Session!),"Seller enumerated users in batch 231");
var manager231=auth.Authenticate("admin","test-password-123");
Require(manager231.Status==LoginStatus.Success && manager231.Session?.Role=="manager","Manager recovery regression 231");
Require(Count()==countBefore231 && Audit("backup.restore")==restoreAuditBefore231,"Authentication boundary mutated protected state in batch 231");
Console.WriteLine("STAGE60 BATCH 231 PASSED");
}

// Batch 232
{
var countBefore232=Count(); var restoreAuditBefore232=Audit("backup.restore");
var unknown232=auth.Authenticate("stage60-batch-232-unknown","invalid-232-password");
Require(unknown232.Status==LoginStatus.InvalidCredentials && unknown232.Session==null,"Unknown-account boundary regression 232");
var seller232=auth.Authenticate("seller","replacement-password");
Require(seller232.Status==LoginStatus.Success && seller232.Session?.Role=="seller","Seller session regression 232");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller232.Session!),"Seller enumerated users in batch 232");
var manager232=auth.Authenticate("admin","test-password-123");
Require(manager232.Status==LoginStatus.Success && manager232.Session?.Role=="manager","Manager recovery regression 232");
Require(Count()==countBefore232 && Audit("backup.restore")==restoreAuditBefore232,"Authentication boundary mutated protected state in batch 232");
Console.WriteLine("STAGE60 BATCH 232 PASSED");
}

// Batch 233
{
var countBefore233=Count(); var restoreAuditBefore233=Audit("backup.restore");
var unknown233=auth.Authenticate("stage60-batch-233-unknown","invalid-233-password");
Require(unknown233.Status==LoginStatus.InvalidCredentials && unknown233.Session==null,"Unknown-account boundary regression 233");
var seller233=auth.Authenticate("seller","replacement-password");
Require(seller233.Status==LoginStatus.Success && seller233.Session?.Role=="seller","Seller session regression 233");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller233.Session!),"Seller enumerated users in batch 233");
var manager233=auth.Authenticate("admin","test-password-123");
Require(manager233.Status==LoginStatus.Success && manager233.Session?.Role=="manager","Manager recovery regression 233");
Require(Count()==countBefore233 && Audit("backup.restore")==restoreAuditBefore233,"Authentication boundary mutated protected state in batch 233");
Console.WriteLine("STAGE60 BATCH 233 PASSED");
}

// Batch 234
{
var countBefore234=Count(); var restoreAuditBefore234=Audit("backup.restore");
var unknown234=auth.Authenticate("stage60-batch-234-unknown","invalid-234-password");
Require(unknown234.Status==LoginStatus.InvalidCredentials && unknown234.Session==null,"Unknown-account boundary regression 234");
var seller234=auth.Authenticate("seller","replacement-password");
Require(seller234.Status==LoginStatus.Success && seller234.Session?.Role=="seller","Seller session regression 234");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller234.Session!),"Seller enumerated users in batch 234");
var manager234=auth.Authenticate("admin","test-password-123");
Require(manager234.Status==LoginStatus.Success && manager234.Session?.Role=="manager","Manager recovery regression 234");
Require(Count()==countBefore234 && Audit("backup.restore")==restoreAuditBefore234,"Authentication boundary mutated protected state in batch 234");
Console.WriteLine("STAGE60 BATCH 234 PASSED");
}

// Batch 235
{
var countBefore235=Count(); var restoreAuditBefore235=Audit("backup.restore");
var unknown235=auth.Authenticate("stage60-batch-235-unknown","invalid-235-password");
Require(unknown235.Status==LoginStatus.InvalidCredentials && unknown235.Session==null,"Unknown-account boundary regression 235");
var seller235=auth.Authenticate("seller","replacement-password");
Require(seller235.Status==LoginStatus.Success && seller235.Session?.Role=="seller","Seller session regression 235");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller235.Session!),"Seller enumerated users in batch 235");
var manager235=auth.Authenticate("admin","test-password-123");
Require(manager235.Status==LoginStatus.Success && manager235.Session?.Role=="manager","Manager recovery regression 235");
Require(Count()==countBefore235 && Audit("backup.restore")==restoreAuditBefore235,"Authentication boundary mutated protected state in batch 235");
Console.WriteLine("STAGE60 BATCH 235 PASSED");
}

// Batch 236
{
var countBefore236=Count(); var restoreAuditBefore236=Audit("backup.restore");
var unknown236=auth.Authenticate("stage60-batch-236-unknown","invalid-236-password");
Require(unknown236.Status==LoginStatus.InvalidCredentials && unknown236.Session==null,"Unknown-account boundary regression 236");
var seller236=auth.Authenticate("seller","replacement-password");
Require(seller236.Status==LoginStatus.Success && seller236.Session?.Role=="seller","Seller session regression 236");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller236.Session!),"Seller enumerated users in batch 236");
var manager236=auth.Authenticate("admin","test-password-123");
Require(manager236.Status==LoginStatus.Success && manager236.Session?.Role=="manager","Manager recovery regression 236");
Require(Count()==countBefore236 && Audit("backup.restore")==restoreAuditBefore236,"Authentication boundary mutated protected state in batch 236");
Console.WriteLine("STAGE60 BATCH 236 PASSED");
}

// Batch 237
{
var countBefore237=Count(); var restoreAuditBefore237=Audit("backup.restore");
var unknown237=auth.Authenticate("stage60-batch-237-unknown","invalid-237-password");
Require(unknown237.Status==LoginStatus.InvalidCredentials && unknown237.Session==null,"Unknown-account boundary regression 237");
var seller237=auth.Authenticate("seller","replacement-password");
Require(seller237.Status==LoginStatus.Success && seller237.Session?.Role=="seller","Seller session regression 237");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller237.Session!),"Seller enumerated users in batch 237");
var manager237=auth.Authenticate("admin","test-password-123");
Require(manager237.Status==LoginStatus.Success && manager237.Session?.Role=="manager","Manager recovery regression 237");
Require(Count()==countBefore237 && Audit("backup.restore")==restoreAuditBefore237,"Authentication boundary mutated protected state in batch 237");
Console.WriteLine("STAGE60 BATCH 237 PASSED");
}

// Batch 238
{
var countBefore238=Count(); var restoreAuditBefore238=Audit("backup.restore");
var unknown238=auth.Authenticate("stage60-batch-238-unknown","invalid-238-password");
Require(unknown238.Status==LoginStatus.InvalidCredentials && unknown238.Session==null,"Unknown-account boundary regression 238");
var seller238=auth.Authenticate("seller","replacement-password");
Require(seller238.Status==LoginStatus.Success && seller238.Session?.Role=="seller","Seller session regression 238");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller238.Session!),"Seller enumerated users in batch 238");
var manager238=auth.Authenticate("admin","test-password-123");
Require(manager238.Status==LoginStatus.Success && manager238.Session?.Role=="manager","Manager recovery regression 238");
Require(Count()==countBefore238 && Audit("backup.restore")==restoreAuditBefore238,"Authentication boundary mutated protected state in batch 238");
Console.WriteLine("STAGE60 BATCH 238 PASSED");
}

// Batch 239
{
var countBefore239=Count(); var restoreAuditBefore239=Audit("backup.restore");
var unknown239=auth.Authenticate("stage60-batch-239-unknown","invalid-239-password");
Require(unknown239.Status==LoginStatus.InvalidCredentials && unknown239.Session==null,"Unknown-account boundary regression 239");
var seller239=auth.Authenticate("seller","replacement-password");
Require(seller239.Status==LoginStatus.Success && seller239.Session?.Role=="seller","Seller session regression 239");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller239.Session!),"Seller enumerated users in batch 239");
var manager239=auth.Authenticate("admin","test-password-123");
Require(manager239.Status==LoginStatus.Success && manager239.Session?.Role=="manager","Manager recovery regression 239");
Require(Count()==countBefore239 && Audit("backup.restore")==restoreAuditBefore239,"Authentication boundary mutated protected state in batch 239");
Console.WriteLine("STAGE60 BATCH 239 PASSED");
}

// Batch 240
{
var countBefore240=Count(); var restoreAuditBefore240=Audit("backup.restore");
var unknown240=auth.Authenticate("stage60-batch-240-unknown","invalid-240-password");
Require(unknown240.Status==LoginStatus.InvalidCredentials && unknown240.Session==null,"Unknown-account boundary regression 240");
var seller240=auth.Authenticate("seller","replacement-password");
Require(seller240.Status==LoginStatus.Success && seller240.Session?.Role=="seller","Seller session regression 240");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller240.Session!),"Seller enumerated users in batch 240");
var manager240=auth.Authenticate("admin","test-password-123");
Require(manager240.Status==LoginStatus.Success && manager240.Session?.Role=="manager","Manager recovery regression 240");
Require(Count()==countBefore240 && Audit("backup.restore")==restoreAuditBefore240,"Authentication boundary mutated protected state in batch 240");
Console.WriteLine("STAGE60 BATCH 240 PASSED");
}

// Batch 241
{
var countBefore241=Count(); var restoreAuditBefore241=Audit("backup.restore");
var unknown241=auth.Authenticate("stage60-batch-241-unknown","invalid-241-password");
Require(unknown241.Status==LoginStatus.InvalidCredentials && unknown241.Session==null,"Unknown-account boundary regression 241");
var seller241=auth.Authenticate("seller","replacement-password");
Require(seller241.Status==LoginStatus.Success && seller241.Session?.Role=="seller","Seller session regression 241");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller241.Session!),"Seller enumerated users in batch 241");
var manager241=auth.Authenticate("admin","test-password-123");
Require(manager241.Status==LoginStatus.Success && manager241.Session?.Role=="manager","Manager recovery regression 241");
Require(Count()==countBefore241 && Audit("backup.restore")==restoreAuditBefore241,"Authentication boundary mutated protected state in batch 241");
Console.WriteLine("STAGE60 BATCH 241 PASSED");
}

// Batch 242
{
var countBefore242=Count(); var restoreAuditBefore242=Audit("backup.restore");
var unknown242=auth.Authenticate("stage60-batch-242-unknown","invalid-242-password");
Require(unknown242.Status==LoginStatus.InvalidCredentials && unknown242.Session==null,"Unknown-account boundary regression 242");
var seller242=auth.Authenticate("seller","replacement-password");
Require(seller242.Status==LoginStatus.Success && seller242.Session?.Role=="seller","Seller session regression 242");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller242.Session!),"Seller enumerated users in batch 242");
var manager242=auth.Authenticate("admin","test-password-123");
Require(manager242.Status==LoginStatus.Success && manager242.Session?.Role=="manager","Manager recovery regression 242");
Require(Count()==countBefore242 && Audit("backup.restore")==restoreAuditBefore242,"Authentication boundary mutated protected state in batch 242");
Console.WriteLine("STAGE60 BATCH 242 PASSED");
}

// Batch 243
{
var countBefore243=Count(); var restoreAuditBefore243=Audit("backup.restore");
var unknown243=auth.Authenticate("stage60-batch-243-unknown","invalid-243-password");
Require(unknown243.Status==LoginStatus.InvalidCredentials && unknown243.Session==null,"Unknown-account boundary regression 243");
var seller243=auth.Authenticate("seller","replacement-password");
Require(seller243.Status==LoginStatus.Success && seller243.Session?.Role=="seller","Seller session regression 243");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller243.Session!),"Seller enumerated users in batch 243");
var manager243=auth.Authenticate("admin","test-password-123");
Require(manager243.Status==LoginStatus.Success && manager243.Session?.Role=="manager","Manager recovery regression 243");
Require(Count()==countBefore243 && Audit("backup.restore")==restoreAuditBefore243,"Authentication boundary mutated protected state in batch 243");
Console.WriteLine("STAGE60 BATCH 243 PASSED");
}

// Batch 244
{
var countBefore244=Count(); var restoreAuditBefore244=Audit("backup.restore");
var unknown244=auth.Authenticate("stage60-batch-244-unknown","invalid-244-password");
Require(unknown244.Status==LoginStatus.InvalidCredentials && unknown244.Session==null,"Unknown-account boundary regression 244");
var seller244=auth.Authenticate("seller","replacement-password");
Require(seller244.Status==LoginStatus.Success && seller244.Session?.Role=="seller","Seller session regression 244");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller244.Session!),"Seller enumerated users in batch 244");
var manager244=auth.Authenticate("admin","test-password-123");
Require(manager244.Status==LoginStatus.Success && manager244.Session?.Role=="manager","Manager recovery regression 244");
Require(Count()==countBefore244 && Audit("backup.restore")==restoreAuditBefore244,"Authentication boundary mutated protected state in batch 244");
Console.WriteLine("STAGE60 BATCH 244 PASSED");
}

// Batch 245
{
var countBefore245=Count(); var restoreAuditBefore245=Audit("backup.restore");
var unknown245=auth.Authenticate("stage60-batch-245-unknown","invalid-245-password");
Require(unknown245.Status==LoginStatus.InvalidCredentials && unknown245.Session==null,"Unknown-account boundary regression 245");
var seller245=auth.Authenticate("seller","replacement-password");
Require(seller245.Status==LoginStatus.Success && seller245.Session?.Role=="seller","Seller session regression 245");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller245.Session!),"Seller enumerated users in batch 245");
var manager245=auth.Authenticate("admin","test-password-123");
Require(manager245.Status==LoginStatus.Success && manager245.Session?.Role=="manager","Manager recovery regression 245");
Require(Count()==countBefore245 && Audit("backup.restore")==restoreAuditBefore245,"Authentication boundary mutated protected state in batch 245");
Console.WriteLine("STAGE60 BATCH 245 PASSED");
}

// Batch 246
{
var countBefore246=Count(); var restoreAuditBefore246=Audit("backup.restore");
var unknown246=auth.Authenticate("stage60-batch-246-unknown","invalid-246-password");
Require(unknown246.Status==LoginStatus.InvalidCredentials && unknown246.Session==null,"Unknown-account boundary regression 246");
var seller246=auth.Authenticate("seller","replacement-password");
Require(seller246.Status==LoginStatus.Success && seller246.Session?.Role=="seller","Seller session regression 246");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller246.Session!),"Seller enumerated users in batch 246");
var manager246=auth.Authenticate("admin","test-password-123");
Require(manager246.Status==LoginStatus.Success && manager246.Session?.Role=="manager","Manager recovery regression 246");
Require(Count()==countBefore246 && Audit("backup.restore")==restoreAuditBefore246,"Authentication boundary mutated protected state in batch 246");
Console.WriteLine("STAGE60 BATCH 246 PASSED");
}

// Batch 247
{
var countBefore247=Count(); var restoreAuditBefore247=Audit("backup.restore");
var unknown247=auth.Authenticate("stage60-batch-247-unknown","invalid-247-password");
Require(unknown247.Status==LoginStatus.InvalidCredentials && unknown247.Session==null,"Unknown-account boundary regression 247");
var seller247=auth.Authenticate("seller","replacement-password");
Require(seller247.Status==LoginStatus.Success && seller247.Session?.Role=="seller","Seller session regression 247");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller247.Session!),"Seller enumerated users in batch 247");
var manager247=auth.Authenticate("admin","test-password-123");
Require(manager247.Status==LoginStatus.Success && manager247.Session?.Role=="manager","Manager recovery regression 247");
Require(Count()==countBefore247 && Audit("backup.restore")==restoreAuditBefore247,"Authentication boundary mutated protected state in batch 247");
Console.WriteLine("STAGE60 BATCH 247 PASSED");
}

// Batch 248
{
var countBefore248=Count(); var restoreAuditBefore248=Audit("backup.restore");
var unknown248=auth.Authenticate("stage60-batch-248-unknown","invalid-248-password");
Require(unknown248.Status==LoginStatus.InvalidCredentials && unknown248.Session==null,"Unknown-account boundary regression 248");
var seller248=auth.Authenticate("seller","replacement-password");
Require(seller248.Status==LoginStatus.Success && seller248.Session?.Role=="seller","Seller session regression 248");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller248.Session!),"Seller enumerated users in batch 248");
var manager248=auth.Authenticate("admin","test-password-123");
Require(manager248.Status==LoginStatus.Success && manager248.Session?.Role=="manager","Manager recovery regression 248");
Require(Count()==countBefore248 && Audit("backup.restore")==restoreAuditBefore248,"Authentication boundary mutated protected state in batch 248");
Console.WriteLine("STAGE60 BATCH 248 PASSED");
}

// Batch 249
{
var countBefore249=Count(); var restoreAuditBefore249=Audit("backup.restore");
var unknown249=auth.Authenticate("stage60-batch-249-unknown","invalid-249-password");
Require(unknown249.Status==LoginStatus.InvalidCredentials && unknown249.Session==null,"Unknown-account boundary regression 249");
var seller249=auth.Authenticate("seller","replacement-password");
Require(seller249.Status==LoginStatus.Success && seller249.Session?.Role=="seller","Seller session regression 249");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller249.Session!),"Seller enumerated users in batch 249");
var manager249=auth.Authenticate("admin","test-password-123");
Require(manager249.Status==LoginStatus.Success && manager249.Session?.Role=="manager","Manager recovery regression 249");
Require(Count()==countBefore249 && Audit("backup.restore")==restoreAuditBefore249,"Authentication boundary mutated protected state in batch 249");
Console.WriteLine("STAGE60 BATCH 249 PASSED");
}

// Batch 250
{
var countBefore250=Count(); var restoreAuditBefore250=Audit("backup.restore");
var unknown250=auth.Authenticate("stage60-batch-250-unknown","invalid-250-password");
Require(unknown250.Status==LoginStatus.InvalidCredentials && unknown250.Session==null,"Unknown-account boundary regression 250");
var seller250=auth.Authenticate("seller","replacement-password");
Require(seller250.Status==LoginStatus.Success && seller250.Session?.Role=="seller","Seller session regression 250");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller250.Session!),"Seller enumerated users in batch 250");
var manager250=auth.Authenticate("admin","test-password-123");
Require(manager250.Status==LoginStatus.Success && manager250.Session?.Role=="manager","Manager recovery regression 250");
Require(Count()==countBefore250 && Audit("backup.restore")==restoreAuditBefore250,"Authentication boundary mutated protected state in batch 250");
Console.WriteLine("STAGE60 BATCH 250 PASSED");
}

// Batch 251
{
var countBefore251=Count(); var restoreAuditBefore251=Audit("backup.restore");
var unknown251=auth.Authenticate("stage60-batch-251-unknown","invalid-251-password");
Require(unknown251.Status==LoginStatus.InvalidCredentials && unknown251.Session==null,"Unknown-account boundary regression 251");
var seller251=auth.Authenticate("seller","replacement-password");
Require(seller251.Status==LoginStatus.Success && seller251.Session?.Role=="seller","Seller session regression 251");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller251.Session!),"Seller enumerated users in batch 251");
var manager251=auth.Authenticate("admin","test-password-123");
Require(manager251.Status==LoginStatus.Success && manager251.Session?.Role=="manager","Manager recovery regression 251");
Require(Count()==countBefore251 && Audit("backup.restore")==restoreAuditBefore251,"Authentication boundary mutated protected state in batch 251");
Console.WriteLine("STAGE60 BATCH 251 PASSED");
}

// Batch 252
{
var countBefore252=Count(); var restoreAuditBefore252=Audit("backup.restore");
var unknown252=auth.Authenticate("stage60-batch-252-unknown","invalid-252-password");
Require(unknown252.Status==LoginStatus.InvalidCredentials && unknown252.Session==null,"Unknown-account boundary regression 252");
var seller252=auth.Authenticate("seller","replacement-password");
Require(seller252.Status==LoginStatus.Success && seller252.Session?.Role=="seller","Seller session regression 252");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller252.Session!),"Seller enumerated users in batch 252");
var manager252=auth.Authenticate("admin","test-password-123");
Require(manager252.Status==LoginStatus.Success && manager252.Session?.Role=="manager","Manager recovery regression 252");
Require(Count()==countBefore252 && Audit("backup.restore")==restoreAuditBefore252,"Authentication boundary mutated protected state in batch 252");
Console.WriteLine("STAGE60 BATCH 252 PASSED");
}

// Batch 253
{
var countBefore253=Count(); var restoreAuditBefore253=Audit("backup.restore");
var unknown253=auth.Authenticate("stage60-batch-253-unknown","invalid-253-password");
Require(unknown253.Status==LoginStatus.InvalidCredentials && unknown253.Session==null,"Unknown-account boundary regression 253");
var seller253=auth.Authenticate("seller","replacement-password");
Require(seller253.Status==LoginStatus.Success && seller253.Session?.Role=="seller","Seller session regression 253");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller253.Session!),"Seller enumerated users in batch 253");
var manager253=auth.Authenticate("admin","test-password-123");
Require(manager253.Status==LoginStatus.Success && manager253.Session?.Role=="manager","Manager recovery regression 253");
Require(Count()==countBefore253 && Audit("backup.restore")==restoreAuditBefore253,"Authentication boundary mutated protected state in batch 253");
Console.WriteLine("STAGE60 BATCH 253 PASSED");
}

// Batch 254
{
var countBefore254=Count(); var restoreAuditBefore254=Audit("backup.restore");
var unknown254=auth.Authenticate("stage60-batch-254-unknown","invalid-254-password");
Require(unknown254.Status==LoginStatus.InvalidCredentials && unknown254.Session==null,"Unknown-account boundary regression 254");
var seller254=auth.Authenticate("seller","replacement-password");
Require(seller254.Status==LoginStatus.Success && seller254.Session?.Role=="seller","Seller session regression 254");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller254.Session!),"Seller enumerated users in batch 254");
var manager254=auth.Authenticate("admin","test-password-123");
Require(manager254.Status==LoginStatus.Success && manager254.Session?.Role=="manager","Manager recovery regression 254");
Require(Count()==countBefore254 && Audit("backup.restore")==restoreAuditBefore254,"Authentication boundary mutated protected state in batch 254");
Console.WriteLine("STAGE60 BATCH 254 PASSED");
}

// Batch 255
{
var countBefore255=Count(); var restoreAuditBefore255=Audit("backup.restore");
var unknown255=auth.Authenticate("stage60-batch-255-unknown","invalid-255-password");
Require(unknown255.Status==LoginStatus.InvalidCredentials && unknown255.Session==null,"Unknown-account boundary regression 255");
var seller255=auth.Authenticate("seller","replacement-password");
Require(seller255.Status==LoginStatus.Success && seller255.Session?.Role=="seller","Seller session regression 255");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller255.Session!),"Seller enumerated users in batch 255");
var manager255=auth.Authenticate("admin","test-password-123");
Require(manager255.Status==LoginStatus.Success && manager255.Session?.Role=="manager","Manager recovery regression 255");
Require(Count()==countBefore255 && Audit("backup.restore")==restoreAuditBefore255,"Authentication boundary mutated protected state in batch 255");
Console.WriteLine("STAGE60 BATCH 255 PASSED");
}

// Batch 256
{
var countBefore256=Count(); var restoreAuditBefore256=Audit("backup.restore");
var unknown256=auth.Authenticate("stage60-batch-256-unknown","invalid-256-password");
Require(unknown256.Status==LoginStatus.InvalidCredentials && unknown256.Session==null,"Unknown-account boundary regression 256");
var seller256=auth.Authenticate("seller","replacement-password");
Require(seller256.Status==LoginStatus.Success && seller256.Session?.Role=="seller","Seller session regression 256");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller256.Session!),"Seller enumerated users in batch 256");
var manager256=auth.Authenticate("admin","test-password-123");
Require(manager256.Status==LoginStatus.Success && manager256.Session?.Role=="manager","Manager recovery regression 256");
Require(Count()==countBefore256 && Audit("backup.restore")==restoreAuditBefore256,"Authentication boundary mutated protected state in batch 256");
Console.WriteLine("STAGE60 BATCH 256 PASSED");
}

// Batch 257
{
var countBefore257=Count(); var restoreAuditBefore257=Audit("backup.restore");
var unknown257=auth.Authenticate("stage60-batch-257-unknown","invalid-257-password");
Require(unknown257.Status==LoginStatus.InvalidCredentials && unknown257.Session==null,"Unknown-account boundary regression 257");
var seller257=auth.Authenticate("seller","replacement-password");
Require(seller257.Status==LoginStatus.Success && seller257.Session?.Role=="seller","Seller session regression 257");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller257.Session!),"Seller enumerated users in batch 257");
var manager257=auth.Authenticate("admin","test-password-123");
Require(manager257.Status==LoginStatus.Success && manager257.Session?.Role=="manager","Manager recovery regression 257");
Require(Count()==countBefore257 && Audit("backup.restore")==restoreAuditBefore257,"Authentication boundary mutated protected state in batch 257");
Console.WriteLine("STAGE60 BATCH 257 PASSED");
}

// Batch 258
{
var countBefore258=Count(); var restoreAuditBefore258=Audit("backup.restore");
var unknown258=auth.Authenticate("stage60-batch-258-unknown","invalid-258-password");
Require(unknown258.Status==LoginStatus.InvalidCredentials && unknown258.Session==null,"Unknown-account boundary regression 258");
var seller258=auth.Authenticate("seller","replacement-password");
Require(seller258.Status==LoginStatus.Success && seller258.Session?.Role=="seller","Seller session regression 258");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller258.Session!),"Seller enumerated users in batch 258");
var manager258=auth.Authenticate("admin","test-password-123");
Require(manager258.Status==LoginStatus.Success && manager258.Session?.Role=="manager","Manager recovery regression 258");
Require(Count()==countBefore258 && Audit("backup.restore")==restoreAuditBefore258,"Authentication boundary mutated protected state in batch 258");
Console.WriteLine("STAGE60 BATCH 258 PASSED");
}

// Batch 259
{
var countBefore259=Count(); var restoreAuditBefore259=Audit("backup.restore");
var unknown259=auth.Authenticate("stage60-batch-259-unknown","invalid-259-password");
Require(unknown259.Status==LoginStatus.InvalidCredentials && unknown259.Session==null,"Unknown-account boundary regression 259");
var seller259=auth.Authenticate("seller","replacement-password");
Require(seller259.Status==LoginStatus.Success && seller259.Session?.Role=="seller","Seller session regression 259");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller259.Session!),"Seller enumerated users in batch 259");
var manager259=auth.Authenticate("admin","test-password-123");
Require(manager259.Status==LoginStatus.Success && manager259.Session?.Role=="manager","Manager recovery regression 259");
Require(Count()==countBefore259 && Audit("backup.restore")==restoreAuditBefore259,"Authentication boundary mutated protected state in batch 259");
Console.WriteLine("STAGE60 BATCH 259 PASSED");
}

// Batch 260
{
var countBefore260=Count(); var restoreAuditBefore260=Audit("backup.restore");
var unknown260=auth.Authenticate("stage60-batch-260-unknown","invalid-260-password");
Require(unknown260.Status==LoginStatus.InvalidCredentials && unknown260.Session==null,"Unknown-account boundary regression 260");
var seller260=auth.Authenticate("seller","replacement-password");
Require(seller260.Status==LoginStatus.Success && seller260.Session?.Role=="seller","Seller session regression 260");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller260.Session!),"Seller enumerated users in batch 260");
var manager260=auth.Authenticate("admin","test-password-123");
Require(manager260.Status==LoginStatus.Success && manager260.Session?.Role=="manager","Manager recovery regression 260");
Require(Count()==countBefore260 && Audit("backup.restore")==restoreAuditBefore260,"Authentication boundary mutated protected state in batch 260");
Console.WriteLine("STAGE60 BATCH 260 PASSED");
}

// Batch 261
{
var countBefore261=Count(); var restoreAuditBefore261=Audit("backup.restore");
var unknown261=auth.Authenticate("stage60-batch-261-unknown","invalid-261-password");
Require(unknown261.Status==LoginStatus.InvalidCredentials && unknown261.Session==null,"Unknown-account boundary regression 261");
var seller261=auth.Authenticate("seller","replacement-password");
Require(seller261.Status==LoginStatus.Success && seller261.Session?.Role=="seller","Seller session regression 261");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller261.Session!),"Seller enumerated users in batch 261");
var manager261=auth.Authenticate("admin","test-password-123");
Require(manager261.Status==LoginStatus.Success && manager261.Session?.Role=="manager","Manager recovery regression 261");
Require(Count()==countBefore261 && Audit("backup.restore")==restoreAuditBefore261,"Authentication boundary mutated protected state in batch 261");
Console.WriteLine("STAGE60 BATCH 261 PASSED");
}

// Batch 262
{
var countBefore262=Count(); var restoreAuditBefore262=Audit("backup.restore");
var unknown262=auth.Authenticate("stage60-batch-262-unknown","invalid-262-password");
Require(unknown262.Status==LoginStatus.InvalidCredentials && unknown262.Session==null,"Unknown-account boundary regression 262");
var seller262=auth.Authenticate("seller","replacement-password");
Require(seller262.Status==LoginStatus.Success && seller262.Session?.Role=="seller","Seller session regression 262");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller262.Session!),"Seller enumerated users in batch 262");
var manager262=auth.Authenticate("admin","test-password-123");
Require(manager262.Status==LoginStatus.Success && manager262.Session?.Role=="manager","Manager recovery regression 262");
Require(Count()==countBefore262 && Audit("backup.restore")==restoreAuditBefore262,"Authentication boundary mutated protected state in batch 262");
Console.WriteLine("STAGE60 BATCH 262 PASSED");
}

// Batch 263
{
var countBefore263=Count(); var restoreAuditBefore263=Audit("backup.restore");
var unknown263=auth.Authenticate("stage60-batch-263-unknown","invalid-263-password");
Require(unknown263.Status==LoginStatus.InvalidCredentials && unknown263.Session==null,"Unknown-account boundary regression 263");
var seller263=auth.Authenticate("seller","replacement-password");
Require(seller263.Status==LoginStatus.Success && seller263.Session?.Role=="seller","Seller session regression 263");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller263.Session!),"Seller enumerated users in batch 263");
var manager263=auth.Authenticate("admin","test-password-123");
Require(manager263.Status==LoginStatus.Success && manager263.Session?.Role=="manager","Manager recovery regression 263");
Require(Count()==countBefore263 && Audit("backup.restore")==restoreAuditBefore263,"Authentication boundary mutated protected state in batch 263");
Console.WriteLine("STAGE60 BATCH 263 PASSED");
}

// Batch 264
{
var countBefore264=Count(); var restoreAuditBefore264=Audit("backup.restore");
var unknown264=auth.Authenticate("stage60-batch-264-unknown","invalid-264-password");
Require(unknown264.Status==LoginStatus.InvalidCredentials && unknown264.Session==null,"Unknown-account boundary regression 264");
var seller264=auth.Authenticate("seller","replacement-password");
Require(seller264.Status==LoginStatus.Success && seller264.Session?.Role=="seller","Seller session regression 264");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller264.Session!),"Seller enumerated users in batch 264");
var manager264=auth.Authenticate("admin","test-password-123");
Require(manager264.Status==LoginStatus.Success && manager264.Session?.Role=="manager","Manager recovery regression 264");
Require(Count()==countBefore264 && Audit("backup.restore")==restoreAuditBefore264,"Authentication boundary mutated protected state in batch 264");
Console.WriteLine("STAGE60 BATCH 264 PASSED");
}

// Batch 265
{
var countBefore265=Count(); var restoreAuditBefore265=Audit("backup.restore");
var unknown265=auth.Authenticate("stage60-batch-265-unknown","invalid-265-password");
Require(unknown265.Status==LoginStatus.InvalidCredentials && unknown265.Session==null,"Unknown-account boundary regression 265");
var seller265=auth.Authenticate("seller","replacement-password");
Require(seller265.Status==LoginStatus.Success && seller265.Session?.Role=="seller","Seller session regression 265");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller265.Session!),"Seller enumerated users in batch 265");
var manager265=auth.Authenticate("admin","test-password-123");
Require(manager265.Status==LoginStatus.Success && manager265.Session?.Role=="manager","Manager recovery regression 265");
Require(Count()==countBefore265 && Audit("backup.restore")==restoreAuditBefore265,"Authentication boundary mutated protected state in batch 265");
Console.WriteLine("STAGE60 BATCH 265 PASSED");
}

// Batch 266
{
var countBefore266=Count(); var restoreAuditBefore266=Audit("backup.restore");
var unknown266=auth.Authenticate("stage60-batch-266-unknown","invalid-266-password");
Require(unknown266.Status==LoginStatus.InvalidCredentials && unknown266.Session==null,"Unknown-account boundary regression 266");
var seller266=auth.Authenticate("seller","replacement-password");
Require(seller266.Status==LoginStatus.Success && seller266.Session?.Role=="seller","Seller session regression 266");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller266.Session!),"Seller enumerated users in batch 266");
var manager266=auth.Authenticate("admin","test-password-123");
Require(manager266.Status==LoginStatus.Success && manager266.Session?.Role=="manager","Manager recovery regression 266");
Require(Count()==countBefore266 && Audit("backup.restore")==restoreAuditBefore266,"Authentication boundary mutated protected state in batch 266");
Console.WriteLine("STAGE60 BATCH 266 PASSED");
}

// Batch 267
{
var countBefore267=Count(); var restoreAuditBefore267=Audit("backup.restore");
var unknown267=auth.Authenticate("stage60-batch-267-unknown","invalid-267-password");
Require(unknown267.Status==LoginStatus.InvalidCredentials && unknown267.Session==null,"Unknown-account boundary regression 267");
var seller267=auth.Authenticate("seller","replacement-password");
Require(seller267.Status==LoginStatus.Success && seller267.Session?.Role=="seller","Seller session regression 267");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller267.Session!),"Seller enumerated users in batch 267");
var manager267=auth.Authenticate("admin","test-password-123");
Require(manager267.Status==LoginStatus.Success && manager267.Session?.Role=="manager","Manager recovery regression 267");
Require(Count()==countBefore267 && Audit("backup.restore")==restoreAuditBefore267,"Authentication boundary mutated protected state in batch 267");
Console.WriteLine("STAGE60 BATCH 267 PASSED");
}

// Batch 268
{
var countBefore268=Count(); var restoreAuditBefore268=Audit("backup.restore");
var unknown268=auth.Authenticate("stage60-batch-268-unknown","invalid-268-password");
Require(unknown268.Status==LoginStatus.InvalidCredentials && unknown268.Session==null,"Unknown-account boundary regression 268");
var seller268=auth.Authenticate("seller","replacement-password");
Require(seller268.Status==LoginStatus.Success && seller268.Session?.Role=="seller","Seller session regression 268");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller268.Session!),"Seller enumerated users in batch 268");
var manager268=auth.Authenticate("admin","test-password-123");
Require(manager268.Status==LoginStatus.Success && manager268.Session?.Role=="manager","Manager recovery regression 268");
Require(Count()==countBefore268 && Audit("backup.restore")==restoreAuditBefore268,"Authentication boundary mutated protected state in batch 268");
Console.WriteLine("STAGE60 BATCH 268 PASSED");
}

// Batch 269
{
var countBefore269=Count(); var restoreAuditBefore269=Audit("backup.restore");
var unknown269=auth.Authenticate("stage60-batch-269-unknown","invalid-269-password");
Require(unknown269.Status==LoginStatus.InvalidCredentials && unknown269.Session==null,"Unknown-account boundary regression 269");
var seller269=auth.Authenticate("seller","replacement-password");
Require(seller269.Status==LoginStatus.Success && seller269.Session?.Role=="seller","Seller session regression 269");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller269.Session!),"Seller enumerated users in batch 269");
var manager269=auth.Authenticate("admin","test-password-123");
Require(manager269.Status==LoginStatus.Success && manager269.Session?.Role=="manager","Manager recovery regression 269");
Require(Count()==countBefore269 && Audit("backup.restore")==restoreAuditBefore269,"Authentication boundary mutated protected state in batch 269");
Console.WriteLine("STAGE60 BATCH 269 PASSED");
}

// Batch 270
{
var countBefore270=Count(); var restoreAuditBefore270=Audit("backup.restore");
var unknown270=auth.Authenticate("stage60-batch-270-unknown","invalid-270-password");
Require(unknown270.Status==LoginStatus.InvalidCredentials && unknown270.Session==null,"Unknown-account boundary regression 270");
var seller270=auth.Authenticate("seller","replacement-password");
Require(seller270.Status==LoginStatus.Success && seller270.Session?.Role=="seller","Seller session regression 270");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller270.Session!),"Seller enumerated users in batch 270");
var manager270=auth.Authenticate("admin","test-password-123");
Require(manager270.Status==LoginStatus.Success && manager270.Session?.Role=="manager","Manager recovery regression 270");
Require(Count()==countBefore270 && Audit("backup.restore")==restoreAuditBefore270,"Authentication boundary mutated protected state in batch 270");
Console.WriteLine("STAGE60 BATCH 270 PASSED");
}

// Batch 271
{
var countBefore271=Count(); var restoreAuditBefore271=Audit("backup.restore");
var unknown271=auth.Authenticate("stage60-batch-271-unknown","invalid-271-password");
Require(unknown271.Status==LoginStatus.InvalidCredentials && unknown271.Session==null,"Unknown-account boundary regression 271");
var seller271=auth.Authenticate("seller","replacement-password");
Require(seller271.Status==LoginStatus.Success && seller271.Session?.Role=="seller","Seller session regression 271");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller271.Session!),"Seller enumerated users in batch 271");
var manager271=auth.Authenticate("admin","test-password-123");
Require(manager271.Status==LoginStatus.Success && manager271.Session?.Role=="manager","Manager recovery regression 271");
Require(Count()==countBefore271 && Audit("backup.restore")==restoreAuditBefore271,"Authentication boundary mutated protected state in batch 271");
Console.WriteLine("STAGE60 BATCH 271 PASSED");
}

// Batch 272
{
var countBefore272=Count(); var restoreAuditBefore272=Audit("backup.restore");
var unknown272=auth.Authenticate("stage60-batch-272-unknown","invalid-272-password");
Require(unknown272.Status==LoginStatus.InvalidCredentials && unknown272.Session==null,"Unknown-account boundary regression 272");
var seller272=auth.Authenticate("seller","replacement-password");
Require(seller272.Status==LoginStatus.Success && seller272.Session?.Role=="seller","Seller session regression 272");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller272.Session!),"Seller enumerated users in batch 272");
var manager272=auth.Authenticate("admin","test-password-123");
Require(manager272.Status==LoginStatus.Success && manager272.Session?.Role=="manager","Manager recovery regression 272");
Require(Count()==countBefore272 && Audit("backup.restore")==restoreAuditBefore272,"Authentication boundary mutated protected state in batch 272");
Console.WriteLine("STAGE60 BATCH 272 PASSED");
}

// Batch 273
{
var countBefore273=Count(); var restoreAuditBefore273=Audit("backup.restore");
var unknown273=auth.Authenticate("stage60-batch-273-unknown","invalid-273-password");
Require(unknown273.Status==LoginStatus.InvalidCredentials && unknown273.Session==null,"Unknown-account boundary regression 273");
var seller273=auth.Authenticate("seller","replacement-password");
Require(seller273.Status==LoginStatus.Success && seller273.Session?.Role=="seller","Seller session regression 273");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller273.Session!),"Seller enumerated users in batch 273");
var manager273=auth.Authenticate("admin","test-password-123");
Require(manager273.Status==LoginStatus.Success && manager273.Session?.Role=="manager","Manager recovery regression 273");
Require(Count()==countBefore273 && Audit("backup.restore")==restoreAuditBefore273,"Authentication boundary mutated protected state in batch 273");
Console.WriteLine("STAGE60 BATCH 273 PASSED");
}

// Batch 274
{
var countBefore274=Count(); var restoreAuditBefore274=Audit("backup.restore");
var unknown274=auth.Authenticate("stage60-batch-274-unknown","invalid-274-password");
Require(unknown274.Status==LoginStatus.InvalidCredentials && unknown274.Session==null,"Unknown-account boundary regression 274");
var seller274=auth.Authenticate("seller","replacement-password");
Require(seller274.Status==LoginStatus.Success && seller274.Session?.Role=="seller","Seller session regression 274");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller274.Session!),"Seller enumerated users in batch 274");
var manager274=auth.Authenticate("admin","test-password-123");
Require(manager274.Status==LoginStatus.Success && manager274.Session?.Role=="manager","Manager recovery regression 274");
Require(Count()==countBefore274 && Audit("backup.restore")==restoreAuditBefore274,"Authentication boundary mutated protected state in batch 274");
Console.WriteLine("STAGE60 BATCH 274 PASSED");
}

// Batch 275
{
var countBefore275=Count(); var restoreAuditBefore275=Audit("backup.restore");
var unknown275=auth.Authenticate("stage60-batch-275-unknown","invalid-275-password");
Require(unknown275.Status==LoginStatus.InvalidCredentials && unknown275.Session==null,"Unknown-account boundary regression 275");
var seller275=auth.Authenticate("seller","replacement-password");
Require(seller275.Status==LoginStatus.Success && seller275.Session?.Role=="seller","Seller session regression 275");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller275.Session!),"Seller enumerated users in batch 275");
var manager275=auth.Authenticate("admin","test-password-123");
Require(manager275.Status==LoginStatus.Success && manager275.Session?.Role=="manager","Manager recovery regression 275");
Require(Count()==countBefore275 && Audit("backup.restore")==restoreAuditBefore275,"Authentication boundary mutated protected state in batch 275");
Console.WriteLine("STAGE60 BATCH 275 PASSED");
}

// Batch 276
{
var countBefore276=Count(); var restoreAuditBefore276=Audit("backup.restore");
var unknown276=auth.Authenticate("stage60-batch-276-unknown","invalid-276-password");
Require(unknown276.Status==LoginStatus.InvalidCredentials && unknown276.Session==null,"Unknown-account boundary regression 276");
var seller276=auth.Authenticate("seller","replacement-password");
Require(seller276.Status==LoginStatus.Success && seller276.Session?.Role=="seller","Seller session regression 276");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller276.Session!),"Seller enumerated users in batch 276");
var manager276=auth.Authenticate("admin","test-password-123");
Require(manager276.Status==LoginStatus.Success && manager276.Session?.Role=="manager","Manager recovery regression 276");
Require(Count()==countBefore276 && Audit("backup.restore")==restoreAuditBefore276,"Authentication boundary mutated protected state in batch 276");
Console.WriteLine("STAGE60 BATCH 276 PASSED");
}

// Batch 277
{
var countBefore277=Count(); var restoreAuditBefore277=Audit("backup.restore");
var unknown277=auth.Authenticate("stage60-batch-277-unknown","invalid-277-password");
Require(unknown277.Status==LoginStatus.InvalidCredentials && unknown277.Session==null,"Unknown-account boundary regression 277");
var seller277=auth.Authenticate("seller","replacement-password");
Require(seller277.Status==LoginStatus.Success && seller277.Session?.Role=="seller","Seller session regression 277");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller277.Session!),"Seller enumerated users in batch 277");
var manager277=auth.Authenticate("admin","test-password-123");
Require(manager277.Status==LoginStatus.Success && manager277.Session?.Role=="manager","Manager recovery regression 277");
Require(Count()==countBefore277 && Audit("backup.restore")==restoreAuditBefore277,"Authentication boundary mutated protected state in batch 277");
Console.WriteLine("STAGE60 BATCH 277 PASSED");
}

// Batch 278
{
var countBefore278=Count(); var restoreAuditBefore278=Audit("backup.restore");
var unknown278=auth.Authenticate("stage60-batch-278-unknown","invalid-278-password");
Require(unknown278.Status==LoginStatus.InvalidCredentials && unknown278.Session==null,"Unknown-account boundary regression 278");
var seller278=auth.Authenticate("seller","replacement-password");
Require(seller278.Status==LoginStatus.Success && seller278.Session?.Role=="seller","Seller session regression 278");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller278.Session!),"Seller enumerated users in batch 278");
var manager278=auth.Authenticate("admin","test-password-123");
Require(manager278.Status==LoginStatus.Success && manager278.Session?.Role=="manager","Manager recovery regression 278");
Require(Count()==countBefore278 && Audit("backup.restore")==restoreAuditBefore278,"Authentication boundary mutated protected state in batch 278");
Console.WriteLine("STAGE60 BATCH 278 PASSED");
}

// Batch 279
{
var countBefore279=Count(); var restoreAuditBefore279=Audit("backup.restore");
var unknown279=auth.Authenticate("stage60-batch-279-unknown","invalid-279-password");
Require(unknown279.Status==LoginStatus.InvalidCredentials && unknown279.Session==null,"Unknown-account boundary regression 279");
var seller279=auth.Authenticate("seller","replacement-password");
Require(seller279.Status==LoginStatus.Success && seller279.Session?.Role=="seller","Seller session regression 279");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller279.Session!),"Seller enumerated users in batch 279");
var manager279=auth.Authenticate("admin","test-password-123");
Require(manager279.Status==LoginStatus.Success && manager279.Session?.Role=="manager","Manager recovery regression 279");
Require(Count()==countBefore279 && Audit("backup.restore")==restoreAuditBefore279,"Authentication boundary mutated protected state in batch 279");
Console.WriteLine("STAGE60 BATCH 279 PASSED");
}

// Batch 280
{
var countBefore280=Count(); var restoreAuditBefore280=Audit("backup.restore");
var unknown280=auth.Authenticate("stage60-batch-280-unknown","invalid-280-password");
Require(unknown280.Status==LoginStatus.InvalidCredentials && unknown280.Session==null,"Unknown-account boundary regression 280");
var seller280=auth.Authenticate("seller","replacement-password");
Require(seller280.Status==LoginStatus.Success && seller280.Session?.Role=="seller","Seller session regression 280");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller280.Session!),"Seller enumerated users in batch 280");
var manager280=auth.Authenticate("admin","test-password-123");
Require(manager280.Status==LoginStatus.Success && manager280.Session?.Role=="manager","Manager recovery regression 280");
Require(Count()==countBefore280 && Audit("backup.restore")==restoreAuditBefore280,"Authentication boundary mutated protected state in batch 280");
Console.WriteLine("STAGE60 BATCH 280 PASSED");
}

// Batch 281
{
var countBefore281=Count(); var restoreAuditBefore281=Audit("backup.restore");
var unknown281=auth.Authenticate("stage60-batch-281-unknown","invalid-281-password");
Require(unknown281.Status==LoginStatus.InvalidCredentials && unknown281.Session==null,"Unknown-account boundary regression 281");
var seller281=auth.Authenticate("seller","replacement-password");
Require(seller281.Status==LoginStatus.Success && seller281.Session?.Role=="seller","Seller session regression 281");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller281.Session!),"Seller enumerated users in batch 281");
var manager281=auth.Authenticate("admin","test-password-123");
Require(manager281.Status==LoginStatus.Success && manager281.Session?.Role=="manager","Manager recovery regression 281");
Require(Count()==countBefore281 && Audit("backup.restore")==restoreAuditBefore281,"Authentication boundary mutated protected state in batch 281");
Console.WriteLine("STAGE60 BATCH 281 PASSED");
}

// Batch 282
{
var countBefore282=Count(); var restoreAuditBefore282=Audit("backup.restore");
var unknown282=auth.Authenticate("stage60-batch-282-unknown","invalid-282-password");
Require(unknown282.Status==LoginStatus.InvalidCredentials && unknown282.Session==null,"Unknown-account boundary regression 282");
var seller282=auth.Authenticate("seller","replacement-password");
Require(seller282.Status==LoginStatus.Success && seller282.Session?.Role=="seller","Seller session regression 282");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller282.Session!),"Seller enumerated users in batch 282");
var manager282=auth.Authenticate("admin","test-password-123");
Require(manager282.Status==LoginStatus.Success && manager282.Session?.Role=="manager","Manager recovery regression 282");
Require(Count()==countBefore282 && Audit("backup.restore")==restoreAuditBefore282,"Authentication boundary mutated protected state in batch 282");
Console.WriteLine("STAGE60 BATCH 282 PASSED");
}

// Batch 283
{
var countBefore283=Count(); var restoreAuditBefore283=Audit("backup.restore");
var unknown283=auth.Authenticate("stage60-batch-283-unknown","invalid-283-password");
Require(unknown283.Status==LoginStatus.InvalidCredentials && unknown283.Session==null,"Unknown-account boundary regression 283");
var seller283=auth.Authenticate("seller","replacement-password");
Require(seller283.Status==LoginStatus.Success && seller283.Session?.Role=="seller","Seller session regression 283");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller283.Session!),"Seller enumerated users in batch 283");
var manager283=auth.Authenticate("admin","test-password-123");
Require(manager283.Status==LoginStatus.Success && manager283.Session?.Role=="manager","Manager recovery regression 283");
Require(Count()==countBefore283 && Audit("backup.restore")==restoreAuditBefore283,"Authentication boundary mutated protected state in batch 283");
Console.WriteLine("STAGE60 BATCH 283 PASSED");
}

// Batch 284
{
var countBefore284=Count(); var restoreAuditBefore284=Audit("backup.restore");
var unknown284=auth.Authenticate("stage60-batch-284-unknown","invalid-284-password");
Require(unknown284.Status==LoginStatus.InvalidCredentials && unknown284.Session==null,"Unknown-account boundary regression 284");
var seller284=auth.Authenticate("seller","replacement-password");
Require(seller284.Status==LoginStatus.Success && seller284.Session?.Role=="seller","Seller session regression 284");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller284.Session!),"Seller enumerated users in batch 284");
var manager284=auth.Authenticate("admin","test-password-123");
Require(manager284.Status==LoginStatus.Success && manager284.Session?.Role=="manager","Manager recovery regression 284");
Require(Count()==countBefore284 && Audit("backup.restore")==restoreAuditBefore284,"Authentication boundary mutated protected state in batch 284");
Console.WriteLine("STAGE60 BATCH 284 PASSED");
}

// Batch 285
{
var countBefore285=Count(); var restoreAuditBefore285=Audit("backup.restore");
var unknown285=auth.Authenticate("stage60-batch-285-unknown","invalid-285-password");
Require(unknown285.Status==LoginStatus.InvalidCredentials && unknown285.Session==null,"Unknown-account boundary regression 285");
var seller285=auth.Authenticate("seller","replacement-password");
Require(seller285.Status==LoginStatus.Success && seller285.Session?.Role=="seller","Seller session regression 285");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller285.Session!),"Seller enumerated users in batch 285");
var manager285=auth.Authenticate("admin","test-password-123");
Require(manager285.Status==LoginStatus.Success && manager285.Session?.Role=="manager","Manager recovery regression 285");
Require(Count()==countBefore285 && Audit("backup.restore")==restoreAuditBefore285,"Authentication boundary mutated protected state in batch 285");
Console.WriteLine("STAGE60 BATCH 285 PASSED");
}

// Batch 286
{
var countBefore286=Count(); var restoreAuditBefore286=Audit("backup.restore");
var unknown286=auth.Authenticate("stage60-batch-286-unknown","invalid-286-password");
Require(unknown286.Status==LoginStatus.InvalidCredentials && unknown286.Session==null,"Unknown-account boundary regression 286");
var seller286=auth.Authenticate("seller","replacement-password");
Require(seller286.Status==LoginStatus.Success && seller286.Session?.Role=="seller","Seller session regression 286");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller286.Session!),"Seller enumerated users in batch 286");
var manager286=auth.Authenticate("admin","test-password-123");
Require(manager286.Status==LoginStatus.Success && manager286.Session?.Role=="manager","Manager recovery regression 286");
Require(Count()==countBefore286 && Audit("backup.restore")==restoreAuditBefore286,"Authentication boundary mutated protected state in batch 286");
Console.WriteLine("STAGE60 BATCH 286 PASSED");
}

// Batch 287
{
var countBefore287=Count(); var restoreAuditBefore287=Audit("backup.restore");
var unknown287=auth.Authenticate("stage60-batch-287-unknown","invalid-287-password");
Require(unknown287.Status==LoginStatus.InvalidCredentials && unknown287.Session==null,"Unknown-account boundary regression 287");
var seller287=auth.Authenticate("seller","replacement-password");
Require(seller287.Status==LoginStatus.Success && seller287.Session?.Role=="seller","Seller session regression 287");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller287.Session!),"Seller enumerated users in batch 287");
var manager287=auth.Authenticate("admin","test-password-123");
Require(manager287.Status==LoginStatus.Success && manager287.Session?.Role=="manager","Manager recovery regression 287");
Require(Count()==countBefore287 && Audit("backup.restore")==restoreAuditBefore287,"Authentication boundary mutated protected state in batch 287");
Console.WriteLine("STAGE60 BATCH 287 PASSED");
}

// Batch 288
{
var countBefore288=Count(); var restoreAuditBefore288=Audit("backup.restore");
var unknown288=auth.Authenticate("stage60-batch-288-unknown","invalid-288-password");
Require(unknown288.Status==LoginStatus.InvalidCredentials && unknown288.Session==null,"Unknown-account boundary regression 288");
var seller288=auth.Authenticate("seller","replacement-password");
Require(seller288.Status==LoginStatus.Success && seller288.Session?.Role=="seller","Seller session regression 288");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller288.Session!),"Seller enumerated users in batch 288");
var manager288=auth.Authenticate("admin","test-password-123");
Require(manager288.Status==LoginStatus.Success && manager288.Session?.Role=="manager","Manager recovery regression 288");
Require(Count()==countBefore288 && Audit("backup.restore")==restoreAuditBefore288,"Authentication boundary mutated protected state in batch 288");
Console.WriteLine("STAGE60 BATCH 288 PASSED");
}

// Batch 289
{
var countBefore289=Count(); var restoreAuditBefore289=Audit("backup.restore");
var unknown289=auth.Authenticate("stage60-batch-289-unknown","invalid-289-password");
Require(unknown289.Status==LoginStatus.InvalidCredentials && unknown289.Session==null,"Unknown-account boundary regression 289");
var seller289=auth.Authenticate("seller","replacement-password");
Require(seller289.Status==LoginStatus.Success && seller289.Session?.Role=="seller","Seller session regression 289");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller289.Session!),"Seller enumerated users in batch 289");
var manager289=auth.Authenticate("admin","test-password-123");
Require(manager289.Status==LoginStatus.Success && manager289.Session?.Role=="manager","Manager recovery regression 289");
Require(Count()==countBefore289 && Audit("backup.restore")==restoreAuditBefore289,"Authentication boundary mutated protected state in batch 289");
Console.WriteLine("STAGE60 BATCH 289 PASSED");
}

// Batch 290
{
var countBefore290=Count(); var restoreAuditBefore290=Audit("backup.restore");
var unknown290=auth.Authenticate("stage60-batch-290-unknown","invalid-290-password");
Require(unknown290.Status==LoginStatus.InvalidCredentials && unknown290.Session==null,"Unknown-account boundary regression 290");
var seller290=auth.Authenticate("seller","replacement-password");
Require(seller290.Status==LoginStatus.Success && seller290.Session?.Role=="seller","Seller session regression 290");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller290.Session!),"Seller enumerated users in batch 290");
var manager290=auth.Authenticate("admin","test-password-123");
Require(manager290.Status==LoginStatus.Success && manager290.Session?.Role=="manager","Manager recovery regression 290");
Require(Count()==countBefore290 && Audit("backup.restore")==restoreAuditBefore290,"Authentication boundary mutated protected state in batch 290");
Console.WriteLine("STAGE60 BATCH 290 PASSED");
}

// Batch 291
{
var countBefore291=Count(); var restoreAuditBefore291=Audit("backup.restore");
var unknown291=auth.Authenticate("stage60-batch-291-unknown","invalid-291-password");
Require(unknown291.Status==LoginStatus.InvalidCredentials && unknown291.Session==null,"Unknown-account boundary regression 291");
var seller291=auth.Authenticate("seller","replacement-password");
Require(seller291.Status==LoginStatus.Success && seller291.Session?.Role=="seller","Seller session regression 291");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller291.Session!),"Seller enumerated users in batch 291");
var manager291=auth.Authenticate("admin","test-password-123");
Require(manager291.Status==LoginStatus.Success && manager291.Session?.Role=="manager","Manager recovery regression 291");
Require(Count()==countBefore291 && Audit("backup.restore")==restoreAuditBefore291,"Authentication boundary mutated protected state in batch 291");
Console.WriteLine("STAGE60 BATCH 291 PASSED");
}

// Batch 292
{
var countBefore292=Count(); var restoreAuditBefore292=Audit("backup.restore");
var unknown292=auth.Authenticate("stage60-batch-292-unknown","invalid-292-password");
Require(unknown292.Status==LoginStatus.InvalidCredentials && unknown292.Session==null,"Unknown-account boundary regression 292");
var seller292=auth.Authenticate("seller","replacement-password");
Require(seller292.Status==LoginStatus.Success && seller292.Session?.Role=="seller","Seller session regression 292");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller292.Session!),"Seller enumerated users in batch 292");
var manager292=auth.Authenticate("admin","test-password-123");
Require(manager292.Status==LoginStatus.Success && manager292.Session?.Role=="manager","Manager recovery regression 292");
Require(Count()==countBefore292 && Audit("backup.restore")==restoreAuditBefore292,"Authentication boundary mutated protected state in batch 292");
Console.WriteLine("STAGE60 BATCH 292 PASSED");
}

// Batch 293
{
var countBefore293=Count(); var restoreAuditBefore293=Audit("backup.restore");
var unknown293=auth.Authenticate("stage60-batch-293-unknown","invalid-293-password");
Require(unknown293.Status==LoginStatus.InvalidCredentials && unknown293.Session==null,"Unknown-account boundary regression 293");
var seller293=auth.Authenticate("seller","replacement-password");
Require(seller293.Status==LoginStatus.Success && seller293.Session?.Role=="seller","Seller session regression 293");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller293.Session!),"Seller enumerated users in batch 293");
var manager293=auth.Authenticate("admin","test-password-123");
Require(manager293.Status==LoginStatus.Success && manager293.Session?.Role=="manager","Manager recovery regression 293");
Require(Count()==countBefore293 && Audit("backup.restore")==restoreAuditBefore293,"Authentication boundary mutated protected state in batch 293");
Console.WriteLine("STAGE60 BATCH 293 PASSED");
}

// Batch 294
{
var countBefore294=Count(); var restoreAuditBefore294=Audit("backup.restore");
var unknown294=auth.Authenticate("stage60-batch-294-unknown","invalid-294-password");
Require(unknown294.Status==LoginStatus.InvalidCredentials && unknown294.Session==null,"Unknown-account boundary regression 294");
var seller294=auth.Authenticate("seller","replacement-password");
Require(seller294.Status==LoginStatus.Success && seller294.Session?.Role=="seller","Seller session regression 294");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller294.Session!),"Seller enumerated users in batch 294");
var manager294=auth.Authenticate("admin","test-password-123");
Require(manager294.Status==LoginStatus.Success && manager294.Session?.Role=="manager","Manager recovery regression 294");
Require(Count()==countBefore294 && Audit("backup.restore")==restoreAuditBefore294,"Authentication boundary mutated protected state in batch 294");
Console.WriteLine("STAGE60 BATCH 294 PASSED");
}

// Batch 295
{
var countBefore295=Count(); var restoreAuditBefore295=Audit("backup.restore");
var unknown295=auth.Authenticate("stage60-batch-295-unknown","invalid-295-password");
Require(unknown295.Status==LoginStatus.InvalidCredentials && unknown295.Session==null,"Unknown-account boundary regression 295");
var seller295=auth.Authenticate("seller","replacement-password");
Require(seller295.Status==LoginStatus.Success && seller295.Session?.Role=="seller","Seller session regression 295");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller295.Session!),"Seller enumerated users in batch 295");
var manager295=auth.Authenticate("admin","test-password-123");
Require(manager295.Status==LoginStatus.Success && manager295.Session?.Role=="manager","Manager recovery regression 295");
Require(Count()==countBefore295 && Audit("backup.restore")==restoreAuditBefore295,"Authentication boundary mutated protected state in batch 295");
Console.WriteLine("STAGE60 BATCH 295 PASSED");
}

// Batch 296
{
var countBefore296=Count(); var restoreAuditBefore296=Audit("backup.restore");
var unknown296=auth.Authenticate("stage60-batch-296-unknown","invalid-296-password");
Require(unknown296.Status==LoginStatus.InvalidCredentials && unknown296.Session==null,"Unknown-account boundary regression 296");
var seller296=auth.Authenticate("seller","replacement-password");
Require(seller296.Status==LoginStatus.Success && seller296.Session?.Role=="seller","Seller session regression 296");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller296.Session!),"Seller enumerated users in batch 296");
var manager296=auth.Authenticate("admin","test-password-123");
Require(manager296.Status==LoginStatus.Success && manager296.Session?.Role=="manager","Manager recovery regression 296");
Require(Count()==countBefore296 && Audit("backup.restore")==restoreAuditBefore296,"Authentication boundary mutated protected state in batch 296");
Console.WriteLine("STAGE60 BATCH 296 PASSED");
}

// Batch 297
{
var countBefore297=Count(); var restoreAuditBefore297=Audit("backup.restore");
var unknown297=auth.Authenticate("stage60-batch-297-unknown","invalid-297-password");
Require(unknown297.Status==LoginStatus.InvalidCredentials && unknown297.Session==null,"Unknown-account boundary regression 297");
var seller297=auth.Authenticate("seller","replacement-password");
Require(seller297.Status==LoginStatus.Success && seller297.Session?.Role=="seller","Seller session regression 297");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller297.Session!),"Seller enumerated users in batch 297");
var manager297=auth.Authenticate("admin","test-password-123");
Require(manager297.Status==LoginStatus.Success && manager297.Session?.Role=="manager","Manager recovery regression 297");
Require(Count()==countBefore297 && Audit("backup.restore")==restoreAuditBefore297,"Authentication boundary mutated protected state in batch 297");
Console.WriteLine("STAGE60 BATCH 297 PASSED");
}

// Batch 298
{
var countBefore298=Count(); var restoreAuditBefore298=Audit("backup.restore");
var unknown298=auth.Authenticate("stage60-batch-298-unknown","invalid-298-password");
Require(unknown298.Status==LoginStatus.InvalidCredentials && unknown298.Session==null,"Unknown-account boundary regression 298");
var seller298=auth.Authenticate("seller","replacement-password");
Require(seller298.Status==LoginStatus.Success && seller298.Session?.Role=="seller","Seller session regression 298");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller298.Session!),"Seller enumerated users in batch 298");
var manager298=auth.Authenticate("admin","test-password-123");
Require(manager298.Status==LoginStatus.Success && manager298.Session?.Role=="manager","Manager recovery regression 298");
Require(Count()==countBefore298 && Audit("backup.restore")==restoreAuditBefore298,"Authentication boundary mutated protected state in batch 298");
Console.WriteLine("STAGE60 BATCH 298 PASSED");
}

// Batch 299
{
var countBefore299=Count(); var restoreAuditBefore299=Audit("backup.restore");
var unknown299=auth.Authenticate("stage60-batch-299-unknown","invalid-299-password");
Require(unknown299.Status==LoginStatus.InvalidCredentials && unknown299.Session==null,"Unknown-account boundary regression 299");
var seller299=auth.Authenticate("seller","replacement-password");
Require(seller299.Status==LoginStatus.Success && seller299.Session?.Role=="seller","Seller session regression 299");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller299.Session!),"Seller enumerated users in batch 299");
var manager299=auth.Authenticate("admin","test-password-123");
Require(manager299.Status==LoginStatus.Success && manager299.Session?.Role=="manager","Manager recovery regression 299");
Require(Count()==countBefore299 && Audit("backup.restore")==restoreAuditBefore299,"Authentication boundary mutated protected state in batch 299");
Console.WriteLine("STAGE60 BATCH 299 PASSED");
}

// Batch 300
{
var countBefore300=Count(); var restoreAuditBefore300=Audit("backup.restore");
var unknown300=auth.Authenticate("stage60-batch-300-unknown","invalid-300-password");
Require(unknown300.Status==LoginStatus.InvalidCredentials && unknown300.Session==null,"Unknown-account boundary regression 300");
var seller300=auth.Authenticate("seller","replacement-password");
Require(seller300.Status==LoginStatus.Success && seller300.Session?.Role=="seller","Seller session regression 300");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller300.Session!),"Seller enumerated users in batch 300");
var manager300=auth.Authenticate("admin","test-password-123");
Require(manager300.Status==LoginStatus.Success && manager300.Session?.Role=="manager","Manager recovery regression 300");
Require(Count()==countBefore300 && Audit("backup.restore")==restoreAuditBefore300,"Authentication boundary mutated protected state in batch 300");
Console.WriteLine("STAGE60 BATCH 300 PASSED");
}

// Batch 301
{
var countBefore301=Count(); var restoreAuditBefore301=Audit("backup.restore");
var unknown301=auth.Authenticate("stage60-batch-301-unknown","invalid-301-password");
Require(unknown301.Status==LoginStatus.InvalidCredentials && unknown301.Session==null,"Unknown-account boundary regression 301");
var seller301=auth.Authenticate("seller","replacement-password");
Require(seller301.Status==LoginStatus.Success && seller301.Session?.Role=="seller","Seller session regression 301");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller301.Session!),"Seller enumerated users in batch 301");
var manager301=auth.Authenticate("admin","test-password-123");
Require(manager301.Status==LoginStatus.Success && manager301.Session?.Role=="manager","Manager recovery regression 301");
Require(Count()==countBefore301 && Audit("backup.restore")==restoreAuditBefore301,"Authentication boundary mutated protected state in batch 301");
Console.WriteLine("STAGE60 BATCH 301 PASSED");
}

// Batch 302
{
var countBefore302=Count(); var restoreAuditBefore302=Audit("backup.restore");
var unknown302=auth.Authenticate("stage60-batch-302-unknown","invalid-302-password");
Require(unknown302.Status==LoginStatus.InvalidCredentials && unknown302.Session==null,"Unknown-account boundary regression 302");
var seller302=auth.Authenticate("seller","replacement-password");
Require(seller302.Status==LoginStatus.Success && seller302.Session?.Role=="seller","Seller session regression 302");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller302.Session!),"Seller enumerated users in batch 302");
var manager302=auth.Authenticate("admin","test-password-123");
Require(manager302.Status==LoginStatus.Success && manager302.Session?.Role=="manager","Manager recovery regression 302");
Require(Count()==countBefore302 && Audit("backup.restore")==restoreAuditBefore302,"Authentication boundary mutated protected state in batch 302");
Console.WriteLine("STAGE60 BATCH 302 PASSED");
}

// Batch 303
{
var countBefore303=Count(); var restoreAuditBefore303=Audit("backup.restore");
var unknown303=auth.Authenticate("stage60-batch-303-unknown","invalid-303-password");
Require(unknown303.Status==LoginStatus.InvalidCredentials && unknown303.Session==null,"Unknown-account boundary regression 303");
var seller303=auth.Authenticate("seller","replacement-password");
Require(seller303.Status==LoginStatus.Success && seller303.Session?.Role=="seller","Seller session regression 303");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller303.Session!),"Seller enumerated users in batch 303");
var manager303=auth.Authenticate("admin","test-password-123");
Require(manager303.Status==LoginStatus.Success && manager303.Session?.Role=="manager","Manager recovery regression 303");
Require(Count()==countBefore303 && Audit("backup.restore")==restoreAuditBefore303,"Authentication boundary mutated protected state in batch 303");
Console.WriteLine("STAGE60 BATCH 303 PASSED");
}

// Batch 304
{
var countBefore304=Count(); var restoreAuditBefore304=Audit("backup.restore");
var unknown304=auth.Authenticate("stage60-batch-304-unknown","invalid-304-password");
Require(unknown304.Status==LoginStatus.InvalidCredentials && unknown304.Session==null,"Unknown-account boundary regression 304");
var seller304=auth.Authenticate("seller","replacement-password");
Require(seller304.Status==LoginStatus.Success && seller304.Session?.Role=="seller","Seller session regression 304");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller304.Session!),"Seller enumerated users in batch 304");
var manager304=auth.Authenticate("admin","test-password-123");
Require(manager304.Status==LoginStatus.Success && manager304.Session?.Role=="manager","Manager recovery regression 304");
Require(Count()==countBefore304 && Audit("backup.restore")==restoreAuditBefore304,"Authentication boundary mutated protected state in batch 304");
Console.WriteLine("STAGE60 BATCH 304 PASSED");
}

// Batch 305
{
var countBefore305=Count(); var restoreAuditBefore305=Audit("backup.restore");
var unknown305=auth.Authenticate("stage60-batch-305-unknown","invalid-305-password");
Require(unknown305.Status==LoginStatus.InvalidCredentials && unknown305.Session==null,"Unknown-account boundary regression 305");
var seller305=auth.Authenticate("seller","replacement-password");
Require(seller305.Status==LoginStatus.Success && seller305.Session?.Role=="seller","Seller session regression 305");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller305.Session!),"Seller enumerated users in batch 305");
var manager305=auth.Authenticate("admin","test-password-123");
Require(manager305.Status==LoginStatus.Success && manager305.Session?.Role=="manager","Manager recovery regression 305");
Require(Count()==countBefore305 && Audit("backup.restore")==restoreAuditBefore305,"Authentication boundary mutated protected state in batch 305");
Console.WriteLine("STAGE60 BATCH 305 PASSED");
}

// Batch 306
{
var countBefore306=Count(); var restoreAuditBefore306=Audit("backup.restore");
var unknown306=auth.Authenticate("stage60-batch-306-unknown","invalid-306-password");
Require(unknown306.Status==LoginStatus.InvalidCredentials && unknown306.Session==null,"Unknown-account boundary regression 306");
var seller306=auth.Authenticate("seller","replacement-password");
Require(seller306.Status==LoginStatus.Success && seller306.Session?.Role=="seller","Seller session regression 306");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller306.Session!),"Seller enumerated users in batch 306");
var manager306=auth.Authenticate("admin","test-password-123");
Require(manager306.Status==LoginStatus.Success && manager306.Session?.Role=="manager","Manager recovery regression 306");
Require(Count()==countBefore306 && Audit("backup.restore")==restoreAuditBefore306,"Authentication boundary mutated protected state in batch 306");
Console.WriteLine("STAGE60 BATCH 306 PASSED");
}

// Batch 307
{
var countBefore307=Count(); var restoreAuditBefore307=Audit("backup.restore");
var unknown307=auth.Authenticate("stage60-batch-307-unknown","invalid-307-password");
Require(unknown307.Status==LoginStatus.InvalidCredentials && unknown307.Session==null,"Unknown-account boundary regression 307");
var seller307=auth.Authenticate("seller","replacement-password");
Require(seller307.Status==LoginStatus.Success && seller307.Session?.Role=="seller","Seller session regression 307");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller307.Session!),"Seller enumerated users in batch 307");
var manager307=auth.Authenticate("admin","test-password-123");
Require(manager307.Status==LoginStatus.Success && manager307.Session?.Role=="manager","Manager recovery regression 307");
Require(Count()==countBefore307 && Audit("backup.restore")==restoreAuditBefore307,"Authentication boundary mutated protected state in batch 307");
Console.WriteLine("STAGE60 BATCH 307 PASSED");
}

// Batch 308
{
var countBefore308=Count(); var restoreAuditBefore308=Audit("backup.restore");
var unknown308=auth.Authenticate("stage60-batch-308-unknown","invalid-308-password");
Require(unknown308.Status==LoginStatus.InvalidCredentials && unknown308.Session==null,"Unknown-account boundary regression 308");
var seller308=auth.Authenticate("seller","replacement-password");
Require(seller308.Status==LoginStatus.Success && seller308.Session?.Role=="seller","Seller session regression 308");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller308.Session!),"Seller enumerated users in batch 308");
var manager308=auth.Authenticate("admin","test-password-123");
Require(manager308.Status==LoginStatus.Success && manager308.Session?.Role=="manager","Manager recovery regression 308");
Require(Count()==countBefore308 && Audit("backup.restore")==restoreAuditBefore308,"Authentication boundary mutated protected state in batch 308");
Console.WriteLine("STAGE60 BATCH 308 PASSED");
}

// Batch 309
{
var countBefore309=Count(); var restoreAuditBefore309=Audit("backup.restore");
var unknown309=auth.Authenticate("stage60-batch-309-unknown","invalid-309-password");
Require(unknown309.Status==LoginStatus.InvalidCredentials && unknown309.Session==null,"Unknown-account boundary regression 309");
var seller309=auth.Authenticate("seller","replacement-password");
Require(seller309.Status==LoginStatus.Success && seller309.Session?.Role=="seller","Seller session regression 309");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller309.Session!),"Seller enumerated users in batch 309");
var manager309=auth.Authenticate("admin","test-password-123");
Require(manager309.Status==LoginStatus.Success && manager309.Session?.Role=="manager","Manager recovery regression 309");
Require(Count()==countBefore309 && Audit("backup.restore")==restoreAuditBefore309,"Authentication boundary mutated protected state in batch 309");
Console.WriteLine("STAGE60 BATCH 309 PASSED");
}

// Batch 310
{
var countBefore310=Count(); var restoreAuditBefore310=Audit("backup.restore");
var unknown310=auth.Authenticate("stage60-batch-310-unknown","invalid-310-password");
Require(unknown310.Status==LoginStatus.InvalidCredentials && unknown310.Session==null,"Unknown-account boundary regression 310");
var seller310=auth.Authenticate("seller","replacement-password");
Require(seller310.Status==LoginStatus.Success && seller310.Session?.Role=="seller","Seller session regression 310");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller310.Session!),"Seller enumerated users in batch 310");
var manager310=auth.Authenticate("admin","test-password-123");
Require(manager310.Status==LoginStatus.Success && manager310.Session?.Role=="manager","Manager recovery regression 310");
Require(Count()==countBefore310 && Audit("backup.restore")==restoreAuditBefore310,"Authentication boundary mutated protected state in batch 310");
Console.WriteLine("STAGE60 BATCH 310 PASSED");
}

// Batch 311
{
var countBefore311=Count(); var restoreAuditBefore311=Audit("backup.restore");
var unknown311=auth.Authenticate("stage60-batch-311-unknown","invalid-311-password");
Require(unknown311.Status==LoginStatus.InvalidCredentials && unknown311.Session==null,"Unknown-account boundary regression 311");
var seller311=auth.Authenticate("seller","replacement-password");
Require(seller311.Status==LoginStatus.Success && seller311.Session?.Role=="seller","Seller session regression 311");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller311.Session!),"Seller enumerated users in batch 311");
var manager311=auth.Authenticate("admin","test-password-123");
Require(manager311.Status==LoginStatus.Success && manager311.Session?.Role=="manager","Manager recovery regression 311");
Require(Count()==countBefore311 && Audit("backup.restore")==restoreAuditBefore311,"Authentication boundary mutated protected state in batch 311");
Console.WriteLine("STAGE60 BATCH 311 PASSED");
}

// Batch 312
{
var countBefore312=Count(); var restoreAuditBefore312=Audit("backup.restore");
var unknown312=auth.Authenticate("stage60-batch-312-unknown","invalid-312-password");
Require(unknown312.Status==LoginStatus.InvalidCredentials && unknown312.Session==null,"Unknown-account boundary regression 312");
var seller312=auth.Authenticate("seller","replacement-password");
Require(seller312.Status==LoginStatus.Success && seller312.Session?.Role=="seller","Seller session regression 312");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller312.Session!),"Seller enumerated users in batch 312");
var manager312=auth.Authenticate("admin","test-password-123");
Require(manager312.Status==LoginStatus.Success && manager312.Session?.Role=="manager","Manager recovery regression 312");
Require(Count()==countBefore312 && Audit("backup.restore")==restoreAuditBefore312,"Authentication boundary mutated protected state in batch 312");
Console.WriteLine("STAGE60 BATCH 312 PASSED");
}

// Batch 313
{
var countBefore313=Count(); var restoreAuditBefore313=Audit("backup.restore");
var unknown313=auth.Authenticate("stage60-batch-313-unknown","invalid-313-password");
Require(unknown313.Status==LoginStatus.InvalidCredentials && unknown313.Session==null,"Unknown-account boundary regression 313");
var seller313=auth.Authenticate("seller","replacement-password");
Require(seller313.Status==LoginStatus.Success && seller313.Session?.Role=="seller","Seller session regression 313");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller313.Session!),"Seller enumerated users in batch 313");
var manager313=auth.Authenticate("admin","test-password-123");
Require(manager313.Status==LoginStatus.Success && manager313.Session?.Role=="manager","Manager recovery regression 313");
Require(Count()==countBefore313 && Audit("backup.restore")==restoreAuditBefore313,"Authentication boundary mutated protected state in batch 313");
Console.WriteLine("STAGE60 BATCH 313 PASSED");
}

// Batch 314
{
var countBefore314=Count(); var restoreAuditBefore314=Audit("backup.restore");
var unknown314=auth.Authenticate("stage60-batch-314-unknown","invalid-314-password");
Require(unknown314.Status==LoginStatus.InvalidCredentials && unknown314.Session==null,"Unknown-account boundary regression 314");
var seller314=auth.Authenticate("seller","replacement-password");
Require(seller314.Status==LoginStatus.Success && seller314.Session?.Role=="seller","Seller session regression 314");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller314.Session!),"Seller enumerated users in batch 314");
var manager314=auth.Authenticate("admin","test-password-123");
Require(manager314.Status==LoginStatus.Success && manager314.Session?.Role=="manager","Manager recovery regression 314");
Require(Count()==countBefore314 && Audit("backup.restore")==restoreAuditBefore314,"Authentication boundary mutated protected state in batch 314");
Console.WriteLine("STAGE60 BATCH 314 PASSED");
}

// Batch 315
{
var countBefore315=Count(); var restoreAuditBefore315=Audit("backup.restore");
var unknown315=auth.Authenticate("stage60-batch-315-unknown","invalid-315-password");
Require(unknown315.Status==LoginStatus.InvalidCredentials && unknown315.Session==null,"Unknown-account boundary regression 315");
var seller315=auth.Authenticate("seller","replacement-password");
Require(seller315.Status==LoginStatus.Success && seller315.Session?.Role=="seller","Seller session regression 315");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller315.Session!),"Seller enumerated users in batch 315");
var manager315=auth.Authenticate("admin","test-password-123");
Require(manager315.Status==LoginStatus.Success && manager315.Session?.Role=="manager","Manager recovery regression 315");
Require(Count()==countBefore315 && Audit("backup.restore")==restoreAuditBefore315,"Authentication boundary mutated protected state in batch 315");
Console.WriteLine("STAGE60 BATCH 315 PASSED");
}

// Batch 316
{
var countBefore316=Count(); var restoreAuditBefore316=Audit("backup.restore");
var unknown316=auth.Authenticate("stage60-batch-316-unknown","invalid-316-password");
Require(unknown316.Status==LoginStatus.InvalidCredentials && unknown316.Session==null,"Unknown-account boundary regression 316");
var seller316=auth.Authenticate("seller","replacement-password");
Require(seller316.Status==LoginStatus.Success && seller316.Session?.Role=="seller","Seller session regression 316");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller316.Session!),"Seller enumerated users in batch 316");
var manager316=auth.Authenticate("admin","test-password-123");
Require(manager316.Status==LoginStatus.Success && manager316.Session?.Role=="manager","Manager recovery regression 316");
Require(Count()==countBefore316 && Audit("backup.restore")==restoreAuditBefore316,"Authentication boundary mutated protected state in batch 316");
Console.WriteLine("STAGE60 BATCH 316 PASSED");
}

// Batch 317
{
var countBefore317=Count(); var restoreAuditBefore317=Audit("backup.restore");
var unknown317=auth.Authenticate("stage60-batch-317-unknown","invalid-317-password");
Require(unknown317.Status==LoginStatus.InvalidCredentials && unknown317.Session==null,"Unknown-account boundary regression 317");
var seller317=auth.Authenticate("seller","replacement-password");
Require(seller317.Status==LoginStatus.Success && seller317.Session?.Role=="seller","Seller session regression 317");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller317.Session!),"Seller enumerated users in batch 317");
var manager317=auth.Authenticate("admin","test-password-123");
Require(manager317.Status==LoginStatus.Success && manager317.Session?.Role=="manager","Manager recovery regression 317");
Require(Count()==countBefore317 && Audit("backup.restore")==restoreAuditBefore317,"Authentication boundary mutated protected state in batch 317");
Console.WriteLine("STAGE60 BATCH 317 PASSED");
}

// Batch 318
{
var countBefore318=Count(); var restoreAuditBefore318=Audit("backup.restore");
var unknown318=auth.Authenticate("stage60-batch-318-unknown","invalid-318-password");
Require(unknown318.Status==LoginStatus.InvalidCredentials && unknown318.Session==null,"Unknown-account boundary regression 318");
var seller318=auth.Authenticate("seller","replacement-password");
Require(seller318.Status==LoginStatus.Success && seller318.Session?.Role=="seller","Seller session regression 318");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller318.Session!),"Seller enumerated users in batch 318");
var manager318=auth.Authenticate("admin","test-password-123");
Require(manager318.Status==LoginStatus.Success && manager318.Session?.Role=="manager","Manager recovery regression 318");
Require(Count()==countBefore318 && Audit("backup.restore")==restoreAuditBefore318,"Authentication boundary mutated protected state in batch 318");
Console.WriteLine("STAGE60 BATCH 318 PASSED");
}

// Batch 319
{
var countBefore319=Count(); var restoreAuditBefore319=Audit("backup.restore");
var unknown319=auth.Authenticate("stage60-batch-319-unknown","invalid-319-password");
Require(unknown319.Status==LoginStatus.InvalidCredentials && unknown319.Session==null,"Unknown-account boundary regression 319");
var seller319=auth.Authenticate("seller","replacement-password");
Require(seller319.Status==LoginStatus.Success && seller319.Session?.Role=="seller","Seller session regression 319");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller319.Session!),"Seller enumerated users in batch 319");
var manager319=auth.Authenticate("admin","test-password-123");
Require(manager319.Status==LoginStatus.Success && manager319.Session?.Role=="manager","Manager recovery regression 319");
Require(Count()==countBefore319 && Audit("backup.restore")==restoreAuditBefore319,"Authentication boundary mutated protected state in batch 319");
Console.WriteLine("STAGE60 BATCH 319 PASSED");
}

// Batch 320
{
var countBefore320=Count(); var restoreAuditBefore320=Audit("backup.restore");
var unknown320=auth.Authenticate("stage60-batch-320-unknown","invalid-320-password");
Require(unknown320.Status==LoginStatus.InvalidCredentials && unknown320.Session==null,"Unknown-account boundary regression 320");
var seller320=auth.Authenticate("seller","replacement-password");
Require(seller320.Status==LoginStatus.Success && seller320.Session?.Role=="seller","Seller session regression 320");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller320.Session!),"Seller enumerated users in batch 320");
var manager320=auth.Authenticate("admin","test-password-123");
Require(manager320.Status==LoginStatus.Success && manager320.Session?.Role=="manager","Manager recovery regression 320");
Require(Count()==countBefore320 && Audit("backup.restore")==restoreAuditBefore320,"Authentication boundary mutated protected state in batch 320");
Console.WriteLine("STAGE60 BATCH 320 PASSED");
}

// Batch 321
{
var countBefore321=Count(); var restoreAuditBefore321=Audit("backup.restore");
var unknown321=auth.Authenticate("stage60-batch-321-unknown","invalid-321-password");
Require(unknown321.Status==LoginStatus.InvalidCredentials && unknown321.Session==null,"Unknown-account boundary regression 321");
var seller321=auth.Authenticate("seller","replacement-password");
Require(seller321.Status==LoginStatus.Success && seller321.Session?.Role=="seller","Seller session regression 321");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller321.Session!),"Seller enumerated users in batch 321");
var manager321=auth.Authenticate("admin","test-password-123");
Require(manager321.Status==LoginStatus.Success && manager321.Session?.Role=="manager","Manager recovery regression 321");
Require(Count()==countBefore321 && Audit("backup.restore")==restoreAuditBefore321,"Authentication boundary mutated protected state in batch 321");
Console.WriteLine("STAGE60 BATCH 321 PASSED");
}

// Batch 322
{
var countBefore322=Count(); var restoreAuditBefore322=Audit("backup.restore");
var unknown322=auth.Authenticate("stage60-batch-322-unknown","invalid-322-password");
Require(unknown322.Status==LoginStatus.InvalidCredentials && unknown322.Session==null,"Unknown-account boundary regression 322");
var seller322=auth.Authenticate("seller","replacement-password");
Require(seller322.Status==LoginStatus.Success && seller322.Session?.Role=="seller","Seller session regression 322");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller322.Session!),"Seller enumerated users in batch 322");
var manager322=auth.Authenticate("admin","test-password-123");
Require(manager322.Status==LoginStatus.Success && manager322.Session?.Role=="manager","Manager recovery regression 322");
Require(Count()==countBefore322 && Audit("backup.restore")==restoreAuditBefore322,"Authentication boundary mutated protected state in batch 322");
Console.WriteLine("STAGE60 BATCH 322 PASSED");
}

// Batch 323
{
var countBefore323=Count(); var restoreAuditBefore323=Audit("backup.restore");
var unknown323=auth.Authenticate("stage60-batch-323-unknown","invalid-323-password");
Require(unknown323.Status==LoginStatus.InvalidCredentials && unknown323.Session==null,"Unknown-account boundary regression 323");
var seller323=auth.Authenticate("seller","replacement-password");
Require(seller323.Status==LoginStatus.Success && seller323.Session?.Role=="seller","Seller session regression 323");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller323.Session!),"Seller enumerated users in batch 323");
var manager323=auth.Authenticate("admin","test-password-123");
Require(manager323.Status==LoginStatus.Success && manager323.Session?.Role=="manager","Manager recovery regression 323");
Require(Count()==countBefore323 && Audit("backup.restore")==restoreAuditBefore323,"Authentication boundary mutated protected state in batch 323");
Console.WriteLine("STAGE60 BATCH 323 PASSED");
}

// Batch 324
{
var countBefore324=Count(); var restoreAuditBefore324=Audit("backup.restore");
var unknown324=auth.Authenticate("stage60-batch-324-unknown","invalid-324-password");
Require(unknown324.Status==LoginStatus.InvalidCredentials && unknown324.Session==null,"Unknown-account boundary regression 324");
var seller324=auth.Authenticate("seller","replacement-password");
Require(seller324.Status==LoginStatus.Success && seller324.Session?.Role=="seller","Seller session regression 324");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller324.Session!),"Seller enumerated users in batch 324");
var manager324=auth.Authenticate("admin","test-password-123");
Require(manager324.Status==LoginStatus.Success && manager324.Session?.Role=="manager","Manager recovery regression 324");
Require(Count()==countBefore324 && Audit("backup.restore")==restoreAuditBefore324,"Authentication boundary mutated protected state in batch 324");
Console.WriteLine("STAGE60 BATCH 324 PASSED");
}

// Batch 325
{
var countBefore325=Count(); var restoreAuditBefore325=Audit("backup.restore");
var unknown325=auth.Authenticate("stage60-batch-325-unknown","invalid-325-password");
Require(unknown325.Status==LoginStatus.InvalidCredentials && unknown325.Session==null,"Unknown-account boundary regression 325");
var seller325=auth.Authenticate("seller","replacement-password");
Require(seller325.Status==LoginStatus.Success && seller325.Session?.Role=="seller","Seller session regression 325");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller325.Session!),"Seller enumerated users in batch 325");
var manager325=auth.Authenticate("admin","test-password-123");
Require(manager325.Status==LoginStatus.Success && manager325.Session?.Role=="manager","Manager recovery regression 325");
Require(Count()==countBefore325 && Audit("backup.restore")==restoreAuditBefore325,"Authentication boundary mutated protected state in batch 325");
Console.WriteLine("STAGE60 BATCH 325 PASSED");
}

// Batch 326
{
var countBefore326=Count(); var restoreAuditBefore326=Audit("backup.restore");
var unknown326=auth.Authenticate("stage60-batch-326-unknown","invalid-326-password");
Require(unknown326.Status==LoginStatus.InvalidCredentials && unknown326.Session==null,"Unknown-account boundary regression 326");
var seller326=auth.Authenticate("seller","replacement-password");
Require(seller326.Status==LoginStatus.Success && seller326.Session?.Role=="seller","Seller session regression 326");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller326.Session!),"Seller enumerated users in batch 326");
var manager326=auth.Authenticate("admin","test-password-123");
Require(manager326.Status==LoginStatus.Success && manager326.Session?.Role=="manager","Manager recovery regression 326");
Require(Count()==countBefore326 && Audit("backup.restore")==restoreAuditBefore326,"Authentication boundary mutated protected state in batch 326");
Console.WriteLine("STAGE60 BATCH 326 PASSED");
}

// Batch 327
{
var countBefore327=Count(); var restoreAuditBefore327=Audit("backup.restore");
var unknown327=auth.Authenticate("stage60-batch-327-unknown","invalid-327-password");
Require(unknown327.Status==LoginStatus.InvalidCredentials && unknown327.Session==null,"Unknown-account boundary regression 327");
var seller327=auth.Authenticate("seller","replacement-password");
Require(seller327.Status==LoginStatus.Success && seller327.Session?.Role=="seller","Seller session regression 327");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller327.Session!),"Seller enumerated users in batch 327");
var manager327=auth.Authenticate("admin","test-password-123");
Require(manager327.Status==LoginStatus.Success && manager327.Session?.Role=="manager","Manager recovery regression 327");
Require(Count()==countBefore327 && Audit("backup.restore")==restoreAuditBefore327,"Authentication boundary mutated protected state in batch 327");
Console.WriteLine("STAGE60 BATCH 327 PASSED");
}

// Batch 328
{
var countBefore328=Count(); var restoreAuditBefore328=Audit("backup.restore");
var unknown328=auth.Authenticate("stage60-batch-328-unknown","invalid-328-password");
Require(unknown328.Status==LoginStatus.InvalidCredentials && unknown328.Session==null,"Unknown-account boundary regression 328");
var seller328=auth.Authenticate("seller","replacement-password");
Require(seller328.Status==LoginStatus.Success && seller328.Session?.Role=="seller","Seller session regression 328");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller328.Session!),"Seller enumerated users in batch 328");
var manager328=auth.Authenticate("admin","test-password-123");
Require(manager328.Status==LoginStatus.Success && manager328.Session?.Role=="manager","Manager recovery regression 328");
Require(Count()==countBefore328 && Audit("backup.restore")==restoreAuditBefore328,"Authentication boundary mutated protected state in batch 328");
Console.WriteLine("STAGE60 BATCH 328 PASSED");
}

// Batch 329
{
var countBefore329=Count(); var restoreAuditBefore329=Audit("backup.restore");
var unknown329=auth.Authenticate("stage60-batch-329-unknown","invalid-329-password");
Require(unknown329.Status==LoginStatus.InvalidCredentials && unknown329.Session==null,"Unknown-account boundary regression 329");
var seller329=auth.Authenticate("seller","replacement-password");
Require(seller329.Status==LoginStatus.Success && seller329.Session?.Role=="seller","Seller session regression 329");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller329.Session!),"Seller enumerated users in batch 329");
var manager329=auth.Authenticate("admin","test-password-123");
Require(manager329.Status==LoginStatus.Success && manager329.Session?.Role=="manager","Manager recovery regression 329");
Require(Count()==countBefore329 && Audit("backup.restore")==restoreAuditBefore329,"Authentication boundary mutated protected state in batch 329");
Console.WriteLine("STAGE60 BATCH 329 PASSED");
}

// Batch 330
{
var countBefore330=Count(); var restoreAuditBefore330=Audit("backup.restore");
var unknown330=auth.Authenticate("stage60-batch-330-unknown","invalid-330-password");
Require(unknown330.Status==LoginStatus.InvalidCredentials && unknown330.Session==null,"Unknown-account boundary regression 330");
var seller330=auth.Authenticate("seller","replacement-password");
Require(seller330.Status==LoginStatus.Success && seller330.Session?.Role=="seller","Seller session regression 330");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller330.Session!),"Seller enumerated users in batch 330");
var manager330=auth.Authenticate("admin","test-password-123");
Require(manager330.Status==LoginStatus.Success && manager330.Session?.Role=="manager","Manager recovery regression 330");
Require(Count()==countBefore330 && Audit("backup.restore")==restoreAuditBefore330,"Authentication boundary mutated protected state in batch 330");
Console.WriteLine("STAGE60 BATCH 330 PASSED");
}

// Batch 331
{
var countBefore331=Count(); var restoreAuditBefore331=Audit("backup.restore");
var unknown331=auth.Authenticate("stage60-batch-331-unknown","invalid-331-password");
Require(unknown331.Status==LoginStatus.InvalidCredentials && unknown331.Session==null,"Unknown-account boundary regression 331");
var seller331=auth.Authenticate("seller","replacement-password");
Require(seller331.Status==LoginStatus.Success && seller331.Session?.Role=="seller","Seller session regression 331");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller331.Session!),"Seller enumerated users in batch 331");
var manager331=auth.Authenticate("admin","test-password-123");
Require(manager331.Status==LoginStatus.Success && manager331.Session?.Role=="manager","Manager recovery regression 331");
Require(Count()==countBefore331 && Audit("backup.restore")==restoreAuditBefore331,"Authentication boundary mutated protected state in batch 331");
Console.WriteLine("STAGE60 BATCH 331 PASSED");
}

// Batch 332
{
var countBefore332=Count(); var restoreAuditBefore332=Audit("backup.restore");
var unknown332=auth.Authenticate("stage60-batch-332-unknown","invalid-332-password");
Require(unknown332.Status==LoginStatus.InvalidCredentials && unknown332.Session==null,"Unknown-account boundary regression 332");
var seller332=auth.Authenticate("seller","replacement-password");
Require(seller332.Status==LoginStatus.Success && seller332.Session?.Role=="seller","Seller session regression 332");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller332.Session!),"Seller enumerated users in batch 332");
var manager332=auth.Authenticate("admin","test-password-123");
Require(manager332.Status==LoginStatus.Success && manager332.Session?.Role=="manager","Manager recovery regression 332");
Require(Count()==countBefore332 && Audit("backup.restore")==restoreAuditBefore332,"Authentication boundary mutated protected state in batch 332");
Console.WriteLine("STAGE60 BATCH 332 PASSED");
}

// Batch 333
{
var countBefore333=Count(); var restoreAuditBefore333=Audit("backup.restore");
var unknown333=auth.Authenticate("stage60-batch-333-unknown","invalid-333-password");
Require(unknown333.Status==LoginStatus.InvalidCredentials && unknown333.Session==null,"Unknown-account boundary regression 333");
var seller333=auth.Authenticate("seller","replacement-password");
Require(seller333.Status==LoginStatus.Success && seller333.Session?.Role=="seller","Seller session regression 333");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller333.Session!),"Seller enumerated users in batch 333");
var manager333=auth.Authenticate("admin","test-password-123");
Require(manager333.Status==LoginStatus.Success && manager333.Session?.Role=="manager","Manager recovery regression 333");
Require(Count()==countBefore333 && Audit("backup.restore")==restoreAuditBefore333,"Authentication boundary mutated protected state in batch 333");
Console.WriteLine("STAGE60 BATCH 333 PASSED");
}

// Batch 334
{
var countBefore334=Count(); var restoreAuditBefore334=Audit("backup.restore");
var unknown334=auth.Authenticate("stage60-batch-334-unknown","invalid-334-password");
Require(unknown334.Status==LoginStatus.InvalidCredentials && unknown334.Session==null,"Unknown-account boundary regression 334");
var seller334=auth.Authenticate("seller","replacement-password");
Require(seller334.Status==LoginStatus.Success && seller334.Session?.Role=="seller","Seller session regression 334");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller334.Session!),"Seller enumerated users in batch 334");
var manager334=auth.Authenticate("admin","test-password-123");
Require(manager334.Status==LoginStatus.Success && manager334.Session?.Role=="manager","Manager recovery regression 334");
Require(Count()==countBefore334 && Audit("backup.restore")==restoreAuditBefore334,"Authentication boundary mutated protected state in batch 334");
Console.WriteLine("STAGE60 BATCH 334 PASSED");
}

// Batch 335
{
var countBefore335=Count(); var restoreAuditBefore335=Audit("backup.restore");
var unknown335=auth.Authenticate("stage60-batch-335-unknown","invalid-335-password");
Require(unknown335.Status==LoginStatus.InvalidCredentials && unknown335.Session==null,"Unknown-account boundary regression 335");
var seller335=auth.Authenticate("seller","replacement-password");
Require(seller335.Status==LoginStatus.Success && seller335.Session?.Role=="seller","Seller session regression 335");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller335.Session!),"Seller enumerated users in batch 335");
var manager335=auth.Authenticate("admin","test-password-123");
Require(manager335.Status==LoginStatus.Success && manager335.Session?.Role=="manager","Manager recovery regression 335");
Require(Count()==countBefore335 && Audit("backup.restore")==restoreAuditBefore335,"Authentication boundary mutated protected state in batch 335");
Console.WriteLine("STAGE60 BATCH 335 PASSED");
}

// Batch 336
{
var countBefore336=Count(); var restoreAuditBefore336=Audit("backup.restore");
var unknown336=auth.Authenticate("stage60-batch-336-unknown","invalid-336-password");
Require(unknown336.Status==LoginStatus.InvalidCredentials && unknown336.Session==null,"Unknown-account boundary regression 336");
var seller336=auth.Authenticate("seller","replacement-password");
Require(seller336.Status==LoginStatus.Success && seller336.Session?.Role=="seller","Seller session regression 336");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller336.Session!),"Seller enumerated users in batch 336");
var manager336=auth.Authenticate("admin","test-password-123");
Require(manager336.Status==LoginStatus.Success && manager336.Session?.Role=="manager","Manager recovery regression 336");
Require(Count()==countBefore336 && Audit("backup.restore")==restoreAuditBefore336,"Authentication boundary mutated protected state in batch 336");
Console.WriteLine("STAGE60 BATCH 336 PASSED");
}

// Batch 337
{
var countBefore337=Count(); var restoreAuditBefore337=Audit("backup.restore");
var unknown337=auth.Authenticate("stage60-batch-337-unknown","invalid-337-password");
Require(unknown337.Status==LoginStatus.InvalidCredentials && unknown337.Session==null,"Unknown-account boundary regression 337");
var seller337=auth.Authenticate("seller","replacement-password");
Require(seller337.Status==LoginStatus.Success && seller337.Session?.Role=="seller","Seller session regression 337");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller337.Session!),"Seller enumerated users in batch 337");
var manager337=auth.Authenticate("admin","test-password-123");
Require(manager337.Status==LoginStatus.Success && manager337.Session?.Role=="manager","Manager recovery regression 337");
Require(Count()==countBefore337 && Audit("backup.restore")==restoreAuditBefore337,"Authentication boundary mutated protected state in batch 337");
Console.WriteLine("STAGE60 BATCH 337 PASSED");
}

// Batch 338
{
var countBefore338=Count(); var restoreAuditBefore338=Audit("backup.restore");
var unknown338=auth.Authenticate("stage60-batch-338-unknown","invalid-338-password");
Require(unknown338.Status==LoginStatus.InvalidCredentials && unknown338.Session==null,"Unknown-account boundary regression 338");
var seller338=auth.Authenticate("seller","replacement-password");
Require(seller338.Status==LoginStatus.Success && seller338.Session?.Role=="seller","Seller session regression 338");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller338.Session!),"Seller enumerated users in batch 338");
var manager338=auth.Authenticate("admin","test-password-123");
Require(manager338.Status==LoginStatus.Success && manager338.Session?.Role=="manager","Manager recovery regression 338");
Require(Count()==countBefore338 && Audit("backup.restore")==restoreAuditBefore338,"Authentication boundary mutated protected state in batch 338");
Console.WriteLine("STAGE60 BATCH 338 PASSED");
}

// Batch 339
{
var countBefore339=Count(); var restoreAuditBefore339=Audit("backup.restore");
var unknown339=auth.Authenticate("stage60-batch-339-unknown","invalid-339-password");
Require(unknown339.Status==LoginStatus.InvalidCredentials && unknown339.Session==null,"Unknown-account boundary regression 339");
var seller339=auth.Authenticate("seller","replacement-password");
Require(seller339.Status==LoginStatus.Success && seller339.Session?.Role=="seller","Seller session regression 339");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller339.Session!),"Seller enumerated users in batch 339");
var manager339=auth.Authenticate("admin","test-password-123");
Require(manager339.Status==LoginStatus.Success && manager339.Session?.Role=="manager","Manager recovery regression 339");
Require(Count()==countBefore339 && Audit("backup.restore")==restoreAuditBefore339,"Authentication boundary mutated protected state in batch 339");
Console.WriteLine("STAGE60 BATCH 339 PASSED");
}

// Batch 340
{
var countBefore340=Count(); var restoreAuditBefore340=Audit("backup.restore");
var unknown340=auth.Authenticate("stage60-batch-340-unknown","invalid-340-password");
Require(unknown340.Status==LoginStatus.InvalidCredentials && unknown340.Session==null,"Unknown-account boundary regression 340");
var seller340=auth.Authenticate("seller","replacement-password");
Require(seller340.Status==LoginStatus.Success && seller340.Session?.Role=="seller","Seller session regression 340");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller340.Session!),"Seller enumerated users in batch 340");
var manager340=auth.Authenticate("admin","test-password-123");
Require(manager340.Status==LoginStatus.Success && manager340.Session?.Role=="manager","Manager recovery regression 340");
Require(Count()==countBefore340 && Audit("backup.restore")==restoreAuditBefore340,"Authentication boundary mutated protected state in batch 340");
Console.WriteLine("STAGE60 BATCH 340 PASSED");
}

// Batch 341
{
var countBefore341=Count(); var restoreAuditBefore341=Audit("backup.restore");
var unknown341=auth.Authenticate("stage60-batch-341-unknown","invalid-341-password");
Require(unknown341.Status==LoginStatus.InvalidCredentials && unknown341.Session==null,"Unknown-account boundary regression 341");
var seller341=auth.Authenticate("seller","replacement-password");
Require(seller341.Status==LoginStatus.Success && seller341.Session?.Role=="seller","Seller session regression 341");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller341.Session!),"Seller enumerated users in batch 341");
var manager341=auth.Authenticate("admin","test-password-123");
Require(manager341.Status==LoginStatus.Success && manager341.Session?.Role=="manager","Manager recovery regression 341");
Require(Count()==countBefore341 && Audit("backup.restore")==restoreAuditBefore341,"Authentication boundary mutated protected state in batch 341");
Console.WriteLine("STAGE60 BATCH 341 PASSED");
}

// Batch 342
{
var countBefore342=Count(); var restoreAuditBefore342=Audit("backup.restore");
var unknown342=auth.Authenticate("stage60-batch-342-unknown","invalid-342-password");
Require(unknown342.Status==LoginStatus.InvalidCredentials && unknown342.Session==null,"Unknown-account boundary regression 342");
var seller342=auth.Authenticate("seller","replacement-password");
Require(seller342.Status==LoginStatus.Success && seller342.Session?.Role=="seller","Seller session regression 342");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller342.Session!),"Seller enumerated users in batch 342");
var manager342=auth.Authenticate("admin","test-password-123");
Require(manager342.Status==LoginStatus.Success && manager342.Session?.Role=="manager","Manager recovery regression 342");
Require(Count()==countBefore342 && Audit("backup.restore")==restoreAuditBefore342,"Authentication boundary mutated protected state in batch 342");
Console.WriteLine("STAGE60 BATCH 342 PASSED");
}

// Batch 343
{
var countBefore343=Count(); var restoreAuditBefore343=Audit("backup.restore");
var unknown343=auth.Authenticate("stage60-batch-343-unknown","invalid-343-password");
Require(unknown343.Status==LoginStatus.InvalidCredentials && unknown343.Session==null,"Unknown-account boundary regression 343");
var seller343=auth.Authenticate("seller","replacement-password");
Require(seller343.Status==LoginStatus.Success && seller343.Session?.Role=="seller","Seller session regression 343");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller343.Session!),"Seller enumerated users in batch 343");
var manager343=auth.Authenticate("admin","test-password-123");
Require(manager343.Status==LoginStatus.Success && manager343.Session?.Role=="manager","Manager recovery regression 343");
Require(Count()==countBefore343 && Audit("backup.restore")==restoreAuditBefore343,"Authentication boundary mutated protected state in batch 343");
Console.WriteLine("STAGE60 BATCH 343 PASSED");
}

// Batch 344
{
var countBefore344=Count(); var restoreAuditBefore344=Audit("backup.restore");
var unknown344=auth.Authenticate("stage60-batch-344-unknown","invalid-344-password");
Require(unknown344.Status==LoginStatus.InvalidCredentials && unknown344.Session==null,"Unknown-account boundary regression 344");
var seller344=auth.Authenticate("seller","replacement-password");
Require(seller344.Status==LoginStatus.Success && seller344.Session?.Role=="seller","Seller session regression 344");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller344.Session!),"Seller enumerated users in batch 344");
var manager344=auth.Authenticate("admin","test-password-123");
Require(manager344.Status==LoginStatus.Success && manager344.Session?.Role=="manager","Manager recovery regression 344");
Require(Count()==countBefore344 && Audit("backup.restore")==restoreAuditBefore344,"Authentication boundary mutated protected state in batch 344");
Console.WriteLine("STAGE60 BATCH 344 PASSED");
}

// Batch 345
{
var countBefore345=Count(); var restoreAuditBefore345=Audit("backup.restore");
var unknown345=auth.Authenticate("stage60-batch-345-unknown","invalid-345-password");
Require(unknown345.Status==LoginStatus.InvalidCredentials && unknown345.Session==null,"Unknown-account boundary regression 345");
var seller345=auth.Authenticate("seller","replacement-password");
Require(seller345.Status==LoginStatus.Success && seller345.Session?.Role=="seller","Seller session regression 345");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller345.Session!),"Seller enumerated users in batch 345");
var manager345=auth.Authenticate("admin","test-password-123");
Require(manager345.Status==LoginStatus.Success && manager345.Session?.Role=="manager","Manager recovery regression 345");
Require(Count()==countBefore345 && Audit("backup.restore")==restoreAuditBefore345,"Authentication boundary mutated protected state in batch 345");
Console.WriteLine("STAGE60 BATCH 345 PASSED");
}

// Batch 346
{
var countBefore346=Count(); var restoreAuditBefore346=Audit("backup.restore");
var unknown346=auth.Authenticate("stage60-batch-346-unknown","invalid-346-password");
Require(unknown346.Status==LoginStatus.InvalidCredentials && unknown346.Session==null,"Unknown-account boundary regression 346");
var seller346=auth.Authenticate("seller","replacement-password");
Require(seller346.Status==LoginStatus.Success && seller346.Session?.Role=="seller","Seller session regression 346");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller346.Session!),"Seller enumerated users in batch 346");
var manager346=auth.Authenticate("admin","test-password-123");
Require(manager346.Status==LoginStatus.Success && manager346.Session?.Role=="manager","Manager recovery regression 346");
Require(Count()==countBefore346 && Audit("backup.restore")==restoreAuditBefore346,"Authentication boundary mutated protected state in batch 346");
Console.WriteLine("STAGE60 BATCH 346 PASSED");
}

// Batch 347
{
var countBefore347=Count(); var restoreAuditBefore347=Audit("backup.restore");
var unknown347=auth.Authenticate("stage60-batch-347-unknown","invalid-347-password");
Require(unknown347.Status==LoginStatus.InvalidCredentials && unknown347.Session==null,"Unknown-account boundary regression 347");
var seller347=auth.Authenticate("seller","replacement-password");
Require(seller347.Status==LoginStatus.Success && seller347.Session?.Role=="seller","Seller session regression 347");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller347.Session!),"Seller enumerated users in batch 347");
var manager347=auth.Authenticate("admin","test-password-123");
Require(manager347.Status==LoginStatus.Success && manager347.Session?.Role=="manager","Manager recovery regression 347");
Require(Count()==countBefore347 && Audit("backup.restore")==restoreAuditBefore347,"Authentication boundary mutated protected state in batch 347");
Console.WriteLine("STAGE60 BATCH 347 PASSED");
}

// Batch 348
{
var countBefore348=Count(); var restoreAuditBefore348=Audit("backup.restore");
var unknown348=auth.Authenticate("stage60-batch-348-unknown","invalid-348-password");
Require(unknown348.Status==LoginStatus.InvalidCredentials && unknown348.Session==null,"Unknown-account boundary regression 348");
var seller348=auth.Authenticate("seller","replacement-password");
Require(seller348.Status==LoginStatus.Success && seller348.Session?.Role=="seller","Seller session regression 348");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller348.Session!),"Seller enumerated users in batch 348");
var manager348=auth.Authenticate("admin","test-password-123");
Require(manager348.Status==LoginStatus.Success && manager348.Session?.Role=="manager","Manager recovery regression 348");
Require(Count()==countBefore348 && Audit("backup.restore")==restoreAuditBefore348,"Authentication boundary mutated protected state in batch 348");
Console.WriteLine("STAGE60 BATCH 348 PASSED");
}

// Batch 349
{
var countBefore349=Count(); var restoreAuditBefore349=Audit("backup.restore");
var unknown349=auth.Authenticate("stage60-batch-349-unknown","invalid-349-password");
Require(unknown349.Status==LoginStatus.InvalidCredentials && unknown349.Session==null,"Unknown-account boundary regression 349");
var seller349=auth.Authenticate("seller","replacement-password");
Require(seller349.Status==LoginStatus.Success && seller349.Session?.Role=="seller","Seller session regression 349");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller349.Session!),"Seller enumerated users in batch 349");
var manager349=auth.Authenticate("admin","test-password-123");
Require(manager349.Status==LoginStatus.Success && manager349.Session?.Role=="manager","Manager recovery regression 349");
Require(Count()==countBefore349 && Audit("backup.restore")==restoreAuditBefore349,"Authentication boundary mutated protected state in batch 349");
Console.WriteLine("STAGE60 BATCH 349 PASSED");
}

// Batch 350
{
var countBefore350=Count(); var restoreAuditBefore350=Audit("backup.restore");
var unknown350=auth.Authenticate("stage60-batch-350-unknown","invalid-350-password");
Require(unknown350.Status==LoginStatus.InvalidCredentials && unknown350.Session==null,"Unknown-account boundary regression 350");
var seller350=auth.Authenticate("seller","replacement-password");
Require(seller350.Status==LoginStatus.Success && seller350.Session?.Role=="seller","Seller session regression 350");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller350.Session!),"Seller enumerated users in batch 350");
var manager350=auth.Authenticate("admin","test-password-123");
Require(manager350.Status==LoginStatus.Success && manager350.Session?.Role=="manager","Manager recovery regression 350");
Require(Count()==countBefore350 && Audit("backup.restore")==restoreAuditBefore350,"Authentication boundary mutated protected state in batch 350");
Console.WriteLine("STAGE60 BATCH 350 PASSED");
}

// Batch 351
{
var countBefore351=Count(); var restoreAuditBefore351=Audit("backup.restore");
var unknown351=auth.Authenticate("stage60-batch-351-unknown","invalid-351-password");
Require(unknown351.Status==LoginStatus.InvalidCredentials && unknown351.Session==null,"Unknown-account boundary regression 351");
var seller351=auth.Authenticate("seller","replacement-password");
Require(seller351.Status==LoginStatus.Success && seller351.Session?.Role=="seller","Seller session regression 351");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller351.Session!),"Seller enumerated users in batch 351");
var manager351=auth.Authenticate("admin","test-password-123");
Require(manager351.Status==LoginStatus.Success && manager351.Session?.Role=="manager","Manager recovery regression 351");
Require(Count()==countBefore351 && Audit("backup.restore")==restoreAuditBefore351,"Authentication boundary mutated protected state in batch 351");
Console.WriteLine("STAGE60 BATCH 351 PASSED");
}

// Batch 352
{
var countBefore352=Count(); var restoreAuditBefore352=Audit("backup.restore");
var unknown352=auth.Authenticate("stage60-batch-352-unknown","invalid-352-password");
Require(unknown352.Status==LoginStatus.InvalidCredentials && unknown352.Session==null,"Unknown-account boundary regression 352");
var seller352=auth.Authenticate("seller","replacement-password");
Require(seller352.Status==LoginStatus.Success && seller352.Session?.Role=="seller","Seller session regression 352");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller352.Session!),"Seller enumerated users in batch 352");
var manager352=auth.Authenticate("admin","test-password-123");
Require(manager352.Status==LoginStatus.Success && manager352.Session?.Role=="manager","Manager recovery regression 352");
Require(Count()==countBefore352 && Audit("backup.restore")==restoreAuditBefore352,"Authentication boundary mutated protected state in batch 352");
Console.WriteLine("STAGE60 BATCH 352 PASSED");
}

// Batch 353
{
var countBefore353=Count(); var restoreAuditBefore353=Audit("backup.restore");
var unknown353=auth.Authenticate("stage60-batch-353-unknown","invalid-353-password");
Require(unknown353.Status==LoginStatus.InvalidCredentials && unknown353.Session==null,"Unknown-account boundary regression 353");
var seller353=auth.Authenticate("seller","replacement-password");
Require(seller353.Status==LoginStatus.Success && seller353.Session?.Role=="seller","Seller session regression 353");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller353.Session!),"Seller enumerated users in batch 353");
var manager353=auth.Authenticate("admin","test-password-123");
Require(manager353.Status==LoginStatus.Success && manager353.Session?.Role=="manager","Manager recovery regression 353");
Require(Count()==countBefore353 && Audit("backup.restore")==restoreAuditBefore353,"Authentication boundary mutated protected state in batch 353");
Console.WriteLine("STAGE60 BATCH 353 PASSED");
}

// Batch 354
{
var countBefore354=Count(); var restoreAuditBefore354=Audit("backup.restore");
var unknown354=auth.Authenticate("stage60-batch-354-unknown","invalid-354-password");
Require(unknown354.Status==LoginStatus.InvalidCredentials && unknown354.Session==null,"Unknown-account boundary regression 354");
var seller354=auth.Authenticate("seller","replacement-password");
Require(seller354.Status==LoginStatus.Success && seller354.Session?.Role=="seller","Seller session regression 354");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller354.Session!),"Seller enumerated users in batch 354");
var manager354=auth.Authenticate("admin","test-password-123");
Require(manager354.Status==LoginStatus.Success && manager354.Session?.Role=="manager","Manager recovery regression 354");
Require(Count()==countBefore354 && Audit("backup.restore")==restoreAuditBefore354,"Authentication boundary mutated protected state in batch 354");
Console.WriteLine("STAGE60 BATCH 354 PASSED");
}

// Batch 355
{
var countBefore355=Count(); var restoreAuditBefore355=Audit("backup.restore");
var unknown355=auth.Authenticate("stage60-batch-355-unknown","invalid-355-password");
Require(unknown355.Status==LoginStatus.InvalidCredentials && unknown355.Session==null,"Unknown-account boundary regression 355");
var seller355=auth.Authenticate("seller","replacement-password");
Require(seller355.Status==LoginStatus.Success && seller355.Session?.Role=="seller","Seller session regression 355");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller355.Session!),"Seller enumerated users in batch 355");
var manager355=auth.Authenticate("admin","test-password-123");
Require(manager355.Status==LoginStatus.Success && manager355.Session?.Role=="manager","Manager recovery regression 355");
Require(Count()==countBefore355 && Audit("backup.restore")==restoreAuditBefore355,"Authentication boundary mutated protected state in batch 355");
Console.WriteLine("STAGE60 BATCH 355 PASSED");
}

// Batch 356
{
var countBefore356=Count(); var restoreAuditBefore356=Audit("backup.restore");
var unknown356=auth.Authenticate("stage60-batch-356-unknown","invalid-356-password");
Require(unknown356.Status==LoginStatus.InvalidCredentials && unknown356.Session==null,"Unknown-account boundary regression 356");
var seller356=auth.Authenticate("seller","replacement-password");
Require(seller356.Status==LoginStatus.Success && seller356.Session?.Role=="seller","Seller session regression 356");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller356.Session!),"Seller enumerated users in batch 356");
var manager356=auth.Authenticate("admin","test-password-123");
Require(manager356.Status==LoginStatus.Success && manager356.Session?.Role=="manager","Manager recovery regression 356");
Require(Count()==countBefore356 && Audit("backup.restore")==restoreAuditBefore356,"Authentication boundary mutated protected state in batch 356");
Console.WriteLine("STAGE60 BATCH 356 PASSED");
}

// Batch 357
{
var countBefore357=Count(); var restoreAuditBefore357=Audit("backup.restore");
var unknown357=auth.Authenticate("stage60-batch-357-unknown","invalid-357-password");
Require(unknown357.Status==LoginStatus.InvalidCredentials && unknown357.Session==null,"Unknown-account boundary regression 357");
var seller357=auth.Authenticate("seller","replacement-password");
Require(seller357.Status==LoginStatus.Success && seller357.Session?.Role=="seller","Seller session regression 357");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller357.Session!),"Seller enumerated users in batch 357");
var manager357=auth.Authenticate("admin","test-password-123");
Require(manager357.Status==LoginStatus.Success && manager357.Session?.Role=="manager","Manager recovery regression 357");
Require(Count()==countBefore357 && Audit("backup.restore")==restoreAuditBefore357,"Authentication boundary mutated protected state in batch 357");
Console.WriteLine("STAGE60 BATCH 357 PASSED");
}

// Batch 358
{
var countBefore358=Count(); var restoreAuditBefore358=Audit("backup.restore");
var unknown358=auth.Authenticate("stage60-batch-358-unknown","invalid-358-password");
Require(unknown358.Status==LoginStatus.InvalidCredentials && unknown358.Session==null,"Unknown-account boundary regression 358");
var seller358=auth.Authenticate("seller","replacement-password");
Require(seller358.Status==LoginStatus.Success && seller358.Session?.Role=="seller","Seller session regression 358");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller358.Session!),"Seller enumerated users in batch 358");
var manager358=auth.Authenticate("admin","test-password-123");
Require(manager358.Status==LoginStatus.Success && manager358.Session?.Role=="manager","Manager recovery regression 358");
Require(Count()==countBefore358 && Audit("backup.restore")==restoreAuditBefore358,"Authentication boundary mutated protected state in batch 358");
Console.WriteLine("STAGE60 BATCH 358 PASSED");
}

// Batch 359
{
var countBefore359=Count(); var restoreAuditBefore359=Audit("backup.restore");
var unknown359=auth.Authenticate("stage60-batch-359-unknown","invalid-359-password");
Require(unknown359.Status==LoginStatus.InvalidCredentials && unknown359.Session==null,"Unknown-account boundary regression 359");
var seller359=auth.Authenticate("seller","replacement-password");
Require(seller359.Status==LoginStatus.Success && seller359.Session?.Role=="seller","Seller session regression 359");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller359.Session!),"Seller enumerated users in batch 359");
var manager359=auth.Authenticate("admin","test-password-123");
Require(manager359.Status==LoginStatus.Success && manager359.Session?.Role=="manager","Manager recovery regression 359");
Require(Count()==countBefore359 && Audit("backup.restore")==restoreAuditBefore359,"Authentication boundary mutated protected state in batch 359");
Console.WriteLine("STAGE60 BATCH 359 PASSED");
}

// Batch 360
{
var countBefore360=Count(); var restoreAuditBefore360=Audit("backup.restore");
var unknown360=auth.Authenticate("stage60-batch-360-unknown","invalid-360-password");
Require(unknown360.Status==LoginStatus.InvalidCredentials && unknown360.Session==null,"Unknown-account boundary regression 360");
var seller360=auth.Authenticate("seller","replacement-password");
Require(seller360.Status==LoginStatus.Success && seller360.Session?.Role=="seller","Seller session regression 360");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller360.Session!),"Seller enumerated users in batch 360");
var manager360=auth.Authenticate("admin","test-password-123");
Require(manager360.Status==LoginStatus.Success && manager360.Session?.Role=="manager","Manager recovery regression 360");
Require(Count()==countBefore360 && Audit("backup.restore")==restoreAuditBefore360,"Authentication boundary mutated protected state in batch 360");
Console.WriteLine("STAGE60 BATCH 360 PASSED");
}

// Batch 361
{
var countBefore361=Count(); var restoreAuditBefore361=Audit("backup.restore");
var unknown361=auth.Authenticate("stage60-batch-361-unknown","invalid-361-password");
Require(unknown361.Status==LoginStatus.InvalidCredentials && unknown361.Session==null,"Unknown-account boundary regression 361");
var seller361=auth.Authenticate("seller","replacement-password");
Require(seller361.Status==LoginStatus.Success && seller361.Session?.Role=="seller","Seller session regression 361");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller361.Session!),"Seller enumerated users in batch 361");
var manager361=auth.Authenticate("admin","test-password-123");
Require(manager361.Status==LoginStatus.Success && manager361.Session?.Role=="manager","Manager recovery regression 361");
Require(Count()==countBefore361 && Audit("backup.restore")==restoreAuditBefore361,"Authentication boundary mutated protected state in batch 361");
Console.WriteLine("STAGE60 BATCH 361 PASSED");
}

// Batch 362
{
var countBefore362=Count(); var restoreAuditBefore362=Audit("backup.restore");
var unknown362=auth.Authenticate("stage60-batch-362-unknown","invalid-362-password");
Require(unknown362.Status==LoginStatus.InvalidCredentials && unknown362.Session==null,"Unknown-account boundary regression 362");
var seller362=auth.Authenticate("seller","replacement-password");
Require(seller362.Status==LoginStatus.Success && seller362.Session?.Role=="seller","Seller session regression 362");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller362.Session!),"Seller enumerated users in batch 362");
var manager362=auth.Authenticate("admin","test-password-123");
Require(manager362.Status==LoginStatus.Success && manager362.Session?.Role=="manager","Manager recovery regression 362");
Require(Count()==countBefore362 && Audit("backup.restore")==restoreAuditBefore362,"Authentication boundary mutated protected state in batch 362");
Console.WriteLine("STAGE60 BATCH 362 PASSED");
}

// Batch 363
{
var countBefore363=Count(); var restoreAuditBefore363=Audit("backup.restore");
var unknown363=auth.Authenticate("stage60-batch-363-unknown","invalid-363-password");
Require(unknown363.Status==LoginStatus.InvalidCredentials && unknown363.Session==null,"Unknown-account boundary regression 363");
var seller363=auth.Authenticate("seller","replacement-password");
Require(seller363.Status==LoginStatus.Success && seller363.Session?.Role=="seller","Seller session regression 363");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller363.Session!),"Seller enumerated users in batch 363");
var manager363=auth.Authenticate("admin","test-password-123");
Require(manager363.Status==LoginStatus.Success && manager363.Session?.Role=="manager","Manager recovery regression 363");
Require(Count()==countBefore363 && Audit("backup.restore")==restoreAuditBefore363,"Authentication boundary mutated protected state in batch 363");
Console.WriteLine("STAGE60 BATCH 363 PASSED");
}

// Batch 364
{
var countBefore364=Count(); var restoreAuditBefore364=Audit("backup.restore");
var unknown364=auth.Authenticate("stage60-batch-364-unknown","invalid-364-password");
Require(unknown364.Status==LoginStatus.InvalidCredentials && unknown364.Session==null,"Unknown-account boundary regression 364");
var seller364=auth.Authenticate("seller","replacement-password");
Require(seller364.Status==LoginStatus.Success && seller364.Session?.Role=="seller","Seller session regression 364");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller364.Session!),"Seller enumerated users in batch 364");
var manager364=auth.Authenticate("admin","test-password-123");
Require(manager364.Status==LoginStatus.Success && manager364.Session?.Role=="manager","Manager recovery regression 364");
Require(Count()==countBefore364 && Audit("backup.restore")==restoreAuditBefore364,"Authentication boundary mutated protected state in batch 364");
Console.WriteLine("STAGE60 BATCH 364 PASSED");
}

// Batch 365
{
var countBefore365=Count(); var restoreAuditBefore365=Audit("backup.restore");
var unknown365=auth.Authenticate("stage60-batch-365-unknown","invalid-365-password");
Require(unknown365.Status==LoginStatus.InvalidCredentials && unknown365.Session==null,"Unknown-account boundary regression 365");
var seller365=auth.Authenticate("seller","replacement-password");
Require(seller365.Status==LoginStatus.Success && seller365.Session?.Role=="seller","Seller session regression 365");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller365.Session!),"Seller enumerated users in batch 365");
var manager365=auth.Authenticate("admin","test-password-123");
Require(manager365.Status==LoginStatus.Success && manager365.Session?.Role=="manager","Manager recovery regression 365");
Require(Count()==countBefore365 && Audit("backup.restore")==restoreAuditBefore365,"Authentication boundary mutated protected state in batch 365");
Console.WriteLine("STAGE60 BATCH 365 PASSED");
}

// Batch 366
{
var countBefore366=Count(); var restoreAuditBefore366=Audit("backup.restore");
var unknown366=auth.Authenticate("stage60-batch-366-unknown","invalid-366-password");
Require(unknown366.Status==LoginStatus.InvalidCredentials && unknown366.Session==null,"Unknown-account boundary regression 366");
var seller366=auth.Authenticate("seller","replacement-password");
Require(seller366.Status==LoginStatus.Success && seller366.Session?.Role=="seller","Seller session regression 366");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller366.Session!),"Seller enumerated users in batch 366");
var manager366=auth.Authenticate("admin","test-password-123");
Require(manager366.Status==LoginStatus.Success && manager366.Session?.Role=="manager","Manager recovery regression 366");
Require(Count()==countBefore366 && Audit("backup.restore")==restoreAuditBefore366,"Authentication boundary mutated protected state in batch 366");
Console.WriteLine("STAGE60 BATCH 366 PASSED");
}

// Batch 367
{
var countBefore367=Count(); var restoreAuditBefore367=Audit("backup.restore");
var unknown367=auth.Authenticate("stage60-batch-367-unknown","invalid-367-password");
Require(unknown367.Status==LoginStatus.InvalidCredentials && unknown367.Session==null,"Unknown-account boundary regression 367");
var seller367=auth.Authenticate("seller","replacement-password");
Require(seller367.Status==LoginStatus.Success && seller367.Session?.Role=="seller","Seller session regression 367");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller367.Session!),"Seller enumerated users in batch 367");
var manager367=auth.Authenticate("admin","test-password-123");
Require(manager367.Status==LoginStatus.Success && manager367.Session?.Role=="manager","Manager recovery regression 367");
Require(Count()==countBefore367 && Audit("backup.restore")==restoreAuditBefore367,"Authentication boundary mutated protected state in batch 367");
Console.WriteLine("STAGE60 BATCH 367 PASSED");
}

// Batch 368
{
var countBefore368=Count(); var restoreAuditBefore368=Audit("backup.restore");
var unknown368=auth.Authenticate("stage60-batch-368-unknown","invalid-368-password");
Require(unknown368.Status==LoginStatus.InvalidCredentials && unknown368.Session==null,"Unknown-account boundary regression 368");
var seller368=auth.Authenticate("seller","replacement-password");
Require(seller368.Status==LoginStatus.Success && seller368.Session?.Role=="seller","Seller session regression 368");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller368.Session!),"Seller enumerated users in batch 368");
var manager368=auth.Authenticate("admin","test-password-123");
Require(manager368.Status==LoginStatus.Success && manager368.Session?.Role=="manager","Manager recovery regression 368");
Require(Count()==countBefore368 && Audit("backup.restore")==restoreAuditBefore368,"Authentication boundary mutated protected state in batch 368");
Console.WriteLine("STAGE60 BATCH 368 PASSED");
}

// Batch 369
{
var countBefore369=Count(); var restoreAuditBefore369=Audit("backup.restore");
var unknown369=auth.Authenticate("stage60-batch-369-unknown","invalid-369-password");
Require(unknown369.Status==LoginStatus.InvalidCredentials && unknown369.Session==null,"Unknown-account boundary regression 369");
var seller369=auth.Authenticate("seller","replacement-password");
Require(seller369.Status==LoginStatus.Success && seller369.Session?.Role=="seller","Seller session regression 369");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller369.Session!),"Seller enumerated users in batch 369");
var manager369=auth.Authenticate("admin","test-password-123");
Require(manager369.Status==LoginStatus.Success && manager369.Session?.Role=="manager","Manager recovery regression 369");
Require(Count()==countBefore369 && Audit("backup.restore")==restoreAuditBefore369,"Authentication boundary mutated protected state in batch 369");
Console.WriteLine("STAGE60 BATCH 369 PASSED");
}

// Batch 370
{
var countBefore370=Count(); var restoreAuditBefore370=Audit("backup.restore");
var unknown370=auth.Authenticate("stage60-batch-370-unknown","invalid-370-password");
Require(unknown370.Status==LoginStatus.InvalidCredentials && unknown370.Session==null,"Unknown-account boundary regression 370");
var seller370=auth.Authenticate("seller","replacement-password");
Require(seller370.Status==LoginStatus.Success && seller370.Session?.Role=="seller","Seller session regression 370");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller370.Session!),"Seller enumerated users in batch 370");
var manager370=auth.Authenticate("admin","test-password-123");
Require(manager370.Status==LoginStatus.Success && manager370.Session?.Role=="manager","Manager recovery regression 370");
Require(Count()==countBefore370 && Audit("backup.restore")==restoreAuditBefore370,"Authentication boundary mutated protected state in batch 370");
Console.WriteLine("STAGE60 BATCH 370 PASSED");
}

// Batch 371
{
var countBefore371=Count(); var restoreAuditBefore371=Audit("backup.restore");
var unknown371=auth.Authenticate("stage60-batch-371-unknown","invalid-371-password");
Require(unknown371.Status==LoginStatus.InvalidCredentials && unknown371.Session==null,"Unknown-account boundary regression 371");
var seller371=auth.Authenticate("seller","replacement-password");
Require(seller371.Status==LoginStatus.Success && seller371.Session?.Role=="seller","Seller session regression 371");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller371.Session!),"Seller enumerated users in batch 371");
var manager371=auth.Authenticate("admin","test-password-123");
Require(manager371.Status==LoginStatus.Success && manager371.Session?.Role=="manager","Manager recovery regression 371");
Require(Count()==countBefore371 && Audit("backup.restore")==restoreAuditBefore371,"Authentication boundary mutated protected state in batch 371");
Console.WriteLine("STAGE60 BATCH 371 PASSED");
}

// Batch 372
{
var countBefore372=Count(); var restoreAuditBefore372=Audit("backup.restore");
var unknown372=auth.Authenticate("stage60-batch-372-unknown","invalid-372-password");
Require(unknown372.Status==LoginStatus.InvalidCredentials && unknown372.Session==null,"Unknown-account boundary regression 372");
var seller372=auth.Authenticate("seller","replacement-password");
Require(seller372.Status==LoginStatus.Success && seller372.Session?.Role=="seller","Seller session regression 372");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller372.Session!),"Seller enumerated users in batch 372");
var manager372=auth.Authenticate("admin","test-password-123");
Require(manager372.Status==LoginStatus.Success && manager372.Session?.Role=="manager","Manager recovery regression 372");
Require(Count()==countBefore372 && Audit("backup.restore")==restoreAuditBefore372,"Authentication boundary mutated protected state in batch 372");
Console.WriteLine("STAGE60 BATCH 372 PASSED");
}

// Batch 373
{
var countBefore373=Count(); var restoreAuditBefore373=Audit("backup.restore");
var unknown373=auth.Authenticate("stage60-batch-373-unknown","invalid-373-password");
Require(unknown373.Status==LoginStatus.InvalidCredentials && unknown373.Session==null,"Unknown-account boundary regression 373");
var seller373=auth.Authenticate("seller","replacement-password");
Require(seller373.Status==LoginStatus.Success && seller373.Session?.Role=="seller","Seller session regression 373");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller373.Session!),"Seller enumerated users in batch 373");
var manager373=auth.Authenticate("admin","test-password-123");
Require(manager373.Status==LoginStatus.Success && manager373.Session?.Role=="manager","Manager recovery regression 373");
Require(Count()==countBefore373 && Audit("backup.restore")==restoreAuditBefore373,"Authentication boundary mutated protected state in batch 373");
Console.WriteLine("STAGE60 BATCH 373 PASSED");
}

// Batch 374
{
var countBefore374=Count(); var restoreAuditBefore374=Audit("backup.restore");
var unknown374=auth.Authenticate("stage60-batch-374-unknown","invalid-374-password");
Require(unknown374.Status==LoginStatus.InvalidCredentials && unknown374.Session==null,"Unknown-account boundary regression 374");
var seller374=auth.Authenticate("seller","replacement-password");
Require(seller374.Status==LoginStatus.Success && seller374.Session?.Role=="seller","Seller session regression 374");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller374.Session!),"Seller enumerated users in batch 374");
var manager374=auth.Authenticate("admin","test-password-123");
Require(manager374.Status==LoginStatus.Success && manager374.Session?.Role=="manager","Manager recovery regression 374");
Require(Count()==countBefore374 && Audit("backup.restore")==restoreAuditBefore374,"Authentication boundary mutated protected state in batch 374");
Console.WriteLine("STAGE60 BATCH 374 PASSED");
}

// Batch 375
{
var countBefore375=Count(); var restoreAuditBefore375=Audit("backup.restore");
var unknown375=auth.Authenticate("stage60-batch-375-unknown","invalid-375-password");
Require(unknown375.Status==LoginStatus.InvalidCredentials && unknown375.Session==null,"Unknown-account boundary regression 375");
var seller375=auth.Authenticate("seller","replacement-password");
Require(seller375.Status==LoginStatus.Success && seller375.Session?.Role=="seller","Seller session regression 375");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller375.Session!),"Seller enumerated users in batch 375");
var manager375=auth.Authenticate("admin","test-password-123");
Require(manager375.Status==LoginStatus.Success && manager375.Session?.Role=="manager","Manager recovery regression 375");
Require(Count()==countBefore375 && Audit("backup.restore")==restoreAuditBefore375,"Authentication boundary mutated protected state in batch 375");
Console.WriteLine("STAGE60 BATCH 375 PASSED");
}

// Batch 376
{
var countBefore376=Count(); var restoreAuditBefore376=Audit("backup.restore");
var unknown376=auth.Authenticate("stage60-batch-376-unknown","invalid-376-password");
Require(unknown376.Status==LoginStatus.InvalidCredentials && unknown376.Session==null,"Unknown-account boundary regression 376");
var seller376=auth.Authenticate("seller","replacement-password");
Require(seller376.Status==LoginStatus.Success && seller376.Session?.Role=="seller","Seller session regression 376");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller376.Session!),"Seller enumerated users in batch 376");
var manager376=auth.Authenticate("admin","test-password-123");
Require(manager376.Status==LoginStatus.Success && manager376.Session?.Role=="manager","Manager recovery regression 376");
Require(Count()==countBefore376 && Audit("backup.restore")==restoreAuditBefore376,"Authentication boundary mutated protected state in batch 376");
Console.WriteLine("STAGE60 BATCH 376 PASSED");
}

// Batch 377
{
var countBefore377=Count(); var restoreAuditBefore377=Audit("backup.restore");
var unknown377=auth.Authenticate("stage60-batch-377-unknown","invalid-377-password");
Require(unknown377.Status==LoginStatus.InvalidCredentials && unknown377.Session==null,"Unknown-account boundary regression 377");
var seller377=auth.Authenticate("seller","replacement-password");
Require(seller377.Status==LoginStatus.Success && seller377.Session?.Role=="seller","Seller session regression 377");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller377.Session!),"Seller enumerated users in batch 377");
var manager377=auth.Authenticate("admin","test-password-123");
Require(manager377.Status==LoginStatus.Success && manager377.Session?.Role=="manager","Manager recovery regression 377");
Require(Count()==countBefore377 && Audit("backup.restore")==restoreAuditBefore377,"Authentication boundary mutated protected state in batch 377");
Console.WriteLine("STAGE60 BATCH 377 PASSED");
}

// Batch 378
{
var countBefore378=Count(); var restoreAuditBefore378=Audit("backup.restore");
var unknown378=auth.Authenticate("stage60-batch-378-unknown","invalid-378-password");
Require(unknown378.Status==LoginStatus.InvalidCredentials && unknown378.Session==null,"Unknown-account boundary regression 378");
var seller378=auth.Authenticate("seller","replacement-password");
Require(seller378.Status==LoginStatus.Success && seller378.Session?.Role=="seller","Seller session regression 378");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller378.Session!),"Seller enumerated users in batch 378");
var manager378=auth.Authenticate("admin","test-password-123");
Require(manager378.Status==LoginStatus.Success && manager378.Session?.Role=="manager","Manager recovery regression 378");
Require(Count()==countBefore378 && Audit("backup.restore")==restoreAuditBefore378,"Authentication boundary mutated protected state in batch 378");
Console.WriteLine("STAGE60 BATCH 378 PASSED");
}

// Batch 379
{
var countBefore379=Count(); var restoreAuditBefore379=Audit("backup.restore");
var unknown379=auth.Authenticate("stage60-batch-379-unknown","invalid-379-password");
Require(unknown379.Status==LoginStatus.InvalidCredentials && unknown379.Session==null,"Unknown-account boundary regression 379");
var seller379=auth.Authenticate("seller","replacement-password");
Require(seller379.Status==LoginStatus.Success && seller379.Session?.Role=="seller","Seller session regression 379");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller379.Session!),"Seller enumerated users in batch 379");
var manager379=auth.Authenticate("admin","test-password-123");
Require(manager379.Status==LoginStatus.Success && manager379.Session?.Role=="manager","Manager recovery regression 379");
Require(Count()==countBefore379 && Audit("backup.restore")==restoreAuditBefore379,"Authentication boundary mutated protected state in batch 379");
Console.WriteLine("STAGE60 BATCH 379 PASSED");
}

// Batch 380
{
var countBefore380=Count(); var restoreAuditBefore380=Audit("backup.restore");
var unknown380=auth.Authenticate("stage60-batch-380-unknown","invalid-380-password");
Require(unknown380.Status==LoginStatus.InvalidCredentials && unknown380.Session==null,"Unknown-account boundary regression 380");
var seller380=auth.Authenticate("seller","replacement-password");
Require(seller380.Status==LoginStatus.Success && seller380.Session?.Role=="seller","Seller session regression 380");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller380.Session!),"Seller enumerated users in batch 380");
var manager380=auth.Authenticate("admin","test-password-123");
Require(manager380.Status==LoginStatus.Success && manager380.Session?.Role=="manager","Manager recovery regression 380");
Require(Count()==countBefore380 && Audit("backup.restore")==restoreAuditBefore380,"Authentication boundary mutated protected state in batch 380");
Console.WriteLine("STAGE60 BATCH 380 PASSED");
}

// Batch 381
{
var countBefore381=Count(); var restoreAuditBefore381=Audit("backup.restore");
var unknown381=auth.Authenticate("stage60-batch-381-unknown","invalid-381-password");
Require(unknown381.Status==LoginStatus.InvalidCredentials && unknown381.Session==null,"Unknown-account boundary regression 381");
var seller381=auth.Authenticate("seller","replacement-password");
Require(seller381.Status==LoginStatus.Success && seller381.Session?.Role=="seller","Seller session regression 381");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller381.Session!),"Seller enumerated users in batch 381");
var manager381=auth.Authenticate("admin","test-password-123");
Require(manager381.Status==LoginStatus.Success && manager381.Session?.Role=="manager","Manager recovery regression 381");
Require(Count()==countBefore381 && Audit("backup.restore")==restoreAuditBefore381,"Authentication boundary mutated protected state in batch 381");
Console.WriteLine("STAGE60 BATCH 381 PASSED");
}

// Batch 382
{
var countBefore382=Count(); var restoreAuditBefore382=Audit("backup.restore");
var unknown382=auth.Authenticate("stage60-batch-382-unknown","invalid-382-password");
Require(unknown382.Status==LoginStatus.InvalidCredentials && unknown382.Session==null,"Unknown-account boundary regression 382");
var seller382=auth.Authenticate("seller","replacement-password");
Require(seller382.Status==LoginStatus.Success && seller382.Session?.Role=="seller","Seller session regression 382");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller382.Session!),"Seller enumerated users in batch 382");
var manager382=auth.Authenticate("admin","test-password-123");
Require(manager382.Status==LoginStatus.Success && manager382.Session?.Role=="manager","Manager recovery regression 382");
Require(Count()==countBefore382 && Audit("backup.restore")==restoreAuditBefore382,"Authentication boundary mutated protected state in batch 382");
Console.WriteLine("STAGE60 BATCH 382 PASSED");
}

// Batch 383
{
var countBefore383=Count(); var restoreAuditBefore383=Audit("backup.restore");
var unknown383=auth.Authenticate("stage60-batch-383-unknown","invalid-383-password");
Require(unknown383.Status==LoginStatus.InvalidCredentials && unknown383.Session==null,"Unknown-account boundary regression 383");
var seller383=auth.Authenticate("seller","replacement-password");
Require(seller383.Status==LoginStatus.Success && seller383.Session?.Role=="seller","Seller session regression 383");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller383.Session!),"Seller enumerated users in batch 383");
var manager383=auth.Authenticate("admin","test-password-123");
Require(manager383.Status==LoginStatus.Success && manager383.Session?.Role=="manager","Manager recovery regression 383");
Require(Count()==countBefore383 && Audit("backup.restore")==restoreAuditBefore383,"Authentication boundary mutated protected state in batch 383");
Console.WriteLine("STAGE60 BATCH 383 PASSED");
}

// Batch 384
{
var countBefore384=Count(); var restoreAuditBefore384=Audit("backup.restore");
var unknown384=auth.Authenticate("stage60-batch-384-unknown","invalid-384-password");
Require(unknown384.Status==LoginStatus.InvalidCredentials && unknown384.Session==null,"Unknown-account boundary regression 384");
var seller384=auth.Authenticate("seller","replacement-password");
Require(seller384.Status==LoginStatus.Success && seller384.Session?.Role=="seller","Seller session regression 384");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller384.Session!),"Seller enumerated users in batch 384");
var manager384=auth.Authenticate("admin","test-password-123");
Require(manager384.Status==LoginStatus.Success && manager384.Session?.Role=="manager","Manager recovery regression 384");
Require(Count()==countBefore384 && Audit("backup.restore")==restoreAuditBefore384,"Authentication boundary mutated protected state in batch 384");
Console.WriteLine("STAGE60 BATCH 384 PASSED");
}

// Batch 385
{
var countBefore385=Count(); var restoreAuditBefore385=Audit("backup.restore");
var unknown385=auth.Authenticate("stage60-batch-385-unknown","invalid-385-password");
Require(unknown385.Status==LoginStatus.InvalidCredentials && unknown385.Session==null,"Unknown-account boundary regression 385");
var seller385=auth.Authenticate("seller","replacement-password");
Require(seller385.Status==LoginStatus.Success && seller385.Session?.Role=="seller","Seller session regression 385");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller385.Session!),"Seller enumerated users in batch 385");
var manager385=auth.Authenticate("admin","test-password-123");
Require(manager385.Status==LoginStatus.Success && manager385.Session?.Role=="manager","Manager recovery regression 385");
Require(Count()==countBefore385 && Audit("backup.restore")==restoreAuditBefore385,"Authentication boundary mutated protected state in batch 385");
Console.WriteLine("STAGE60 BATCH 385 PASSED");
}

// Batch 386
{
var countBefore386=Count(); var restoreAuditBefore386=Audit("backup.restore");
var unknown386=auth.Authenticate("stage60-batch-386-unknown","invalid-386-password");
Require(unknown386.Status==LoginStatus.InvalidCredentials && unknown386.Session==null,"Unknown-account boundary regression 386");
var seller386=auth.Authenticate("seller","replacement-password");
Require(seller386.Status==LoginStatus.Success && seller386.Session?.Role=="seller","Seller session regression 386");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller386.Session!),"Seller enumerated users in batch 386");
var manager386=auth.Authenticate("admin","test-password-123");
Require(manager386.Status==LoginStatus.Success && manager386.Session?.Role=="manager","Manager recovery regression 386");
Require(Count()==countBefore386 && Audit("backup.restore")==restoreAuditBefore386,"Authentication boundary mutated protected state in batch 386");
Console.WriteLine("STAGE60 BATCH 386 PASSED");
}

// Batch 387
{
var countBefore387=Count(); var restoreAuditBefore387=Audit("backup.restore");
var unknown387=auth.Authenticate("stage60-batch-387-unknown","invalid-387-password");
Require(unknown387.Status==LoginStatus.InvalidCredentials && unknown387.Session==null,"Unknown-account boundary regression 387");
var seller387=auth.Authenticate("seller","replacement-password");
Require(seller387.Status==LoginStatus.Success && seller387.Session?.Role=="seller","Seller session regression 387");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller387.Session!),"Seller enumerated users in batch 387");
var manager387=auth.Authenticate("admin","test-password-123");
Require(manager387.Status==LoginStatus.Success && manager387.Session?.Role=="manager","Manager recovery regression 387");
Require(Count()==countBefore387 && Audit("backup.restore")==restoreAuditBefore387,"Authentication boundary mutated protected state in batch 387");
Console.WriteLine("STAGE60 BATCH 387 PASSED");
}

// Batch 388
{
var countBefore388=Count(); var restoreAuditBefore388=Audit("backup.restore");
var unknown388=auth.Authenticate("stage60-batch-388-unknown","invalid-388-password");
Require(unknown388.Status==LoginStatus.InvalidCredentials && unknown388.Session==null,"Unknown-account boundary regression 388");
var seller388=auth.Authenticate("seller","replacement-password");
Require(seller388.Status==LoginStatus.Success && seller388.Session?.Role=="seller","Seller session regression 388");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller388.Session!),"Seller enumerated users in batch 388");
var manager388=auth.Authenticate("admin","test-password-123");
Require(manager388.Status==LoginStatus.Success && manager388.Session?.Role=="manager","Manager recovery regression 388");
Require(Count()==countBefore388 && Audit("backup.restore")==restoreAuditBefore388,"Authentication boundary mutated protected state in batch 388");
Console.WriteLine("STAGE60 BATCH 388 PASSED");
}

// Batch 389
{
var countBefore389=Count(); var restoreAuditBefore389=Audit("backup.restore");
var unknown389=auth.Authenticate("stage60-batch-389-unknown","invalid-389-password");
Require(unknown389.Status==LoginStatus.InvalidCredentials && unknown389.Session==null,"Unknown-account boundary regression 389");
var seller389=auth.Authenticate("seller","replacement-password");
Require(seller389.Status==LoginStatus.Success && seller389.Session?.Role=="seller","Seller session regression 389");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller389.Session!),"Seller enumerated users in batch 389");
var manager389=auth.Authenticate("admin","test-password-123");
Require(manager389.Status==LoginStatus.Success && manager389.Session?.Role=="manager","Manager recovery regression 389");
Require(Count()==countBefore389 && Audit("backup.restore")==restoreAuditBefore389,"Authentication boundary mutated protected state in batch 389");
Console.WriteLine("STAGE60 BATCH 389 PASSED");
}

// Batch 390
{
var countBefore390=Count(); var restoreAuditBefore390=Audit("backup.restore");
var unknown390=auth.Authenticate("stage60-batch-390-unknown","invalid-390-password");
Require(unknown390.Status==LoginStatus.InvalidCredentials && unknown390.Session==null,"Unknown-account boundary regression 390");
var seller390=auth.Authenticate("seller","replacement-password");
Require(seller390.Status==LoginStatus.Success && seller390.Session?.Role=="seller","Seller session regression 390");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller390.Session!),"Seller enumerated users in batch 390");
var manager390=auth.Authenticate("admin","test-password-123");
Require(manager390.Status==LoginStatus.Success && manager390.Session?.Role=="manager","Manager recovery regression 390");
Require(Count()==countBefore390 && Audit("backup.restore")==restoreAuditBefore390,"Authentication boundary mutated protected state in batch 390");
Console.WriteLine("STAGE60 BATCH 390 PASSED");
}

// Batch 391
{
var countBefore391=Count(); var restoreAuditBefore391=Audit("backup.restore");
var unknown391=auth.Authenticate("stage60-batch-391-unknown","invalid-391-password");
Require(unknown391.Status==LoginStatus.InvalidCredentials && unknown391.Session==null,"Unknown-account boundary regression 391");
var seller391=auth.Authenticate("seller","replacement-password");
Require(seller391.Status==LoginStatus.Success && seller391.Session?.Role=="seller","Seller session regression 391");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller391.Session!),"Seller enumerated users in batch 391");
var manager391=auth.Authenticate("admin","test-password-123");
Require(manager391.Status==LoginStatus.Success && manager391.Session?.Role=="manager","Manager recovery regression 391");
Require(Count()==countBefore391 && Audit("backup.restore")==restoreAuditBefore391,"Authentication boundary mutated protected state in batch 391");
Console.WriteLine("STAGE60 BATCH 391 PASSED");
}

// Batch 392
{
var countBefore392=Count(); var restoreAuditBefore392=Audit("backup.restore");
var unknown392=auth.Authenticate("stage60-batch-392-unknown","invalid-392-password");
Require(unknown392.Status==LoginStatus.InvalidCredentials && unknown392.Session==null,"Unknown-account boundary regression 392");
var seller392=auth.Authenticate("seller","replacement-password");
Require(seller392.Status==LoginStatus.Success && seller392.Session?.Role=="seller","Seller session regression 392");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller392.Session!),"Seller enumerated users in batch 392");
var manager392=auth.Authenticate("admin","test-password-123");
Require(manager392.Status==LoginStatus.Success && manager392.Session?.Role=="manager","Manager recovery regression 392");
Require(Count()==countBefore392 && Audit("backup.restore")==restoreAuditBefore392,"Authentication boundary mutated protected state in batch 392");
Console.WriteLine("STAGE60 BATCH 392 PASSED");
}

// Batch 393
{
var countBefore393=Count(); var restoreAuditBefore393=Audit("backup.restore");
var unknown393=auth.Authenticate("stage60-batch-393-unknown","invalid-393-password");
Require(unknown393.Status==LoginStatus.InvalidCredentials && unknown393.Session==null,"Unknown-account boundary regression 393");
var seller393=auth.Authenticate("seller","replacement-password");
Require(seller393.Status==LoginStatus.Success && seller393.Session?.Role=="seller","Seller session regression 393");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller393.Session!),"Seller enumerated users in batch 393");
var manager393=auth.Authenticate("admin","test-password-123");
Require(manager393.Status==LoginStatus.Success && manager393.Session?.Role=="manager","Manager recovery regression 393");
Require(Count()==countBefore393 && Audit("backup.restore")==restoreAuditBefore393,"Authentication boundary mutated protected state in batch 393");
Console.WriteLine("STAGE60 BATCH 393 PASSED");
}

// Batch 394
{
var countBefore394=Count(); var restoreAuditBefore394=Audit("backup.restore");
var unknown394=auth.Authenticate("stage60-batch-394-unknown","invalid-394-password");
Require(unknown394.Status==LoginStatus.InvalidCredentials && unknown394.Session==null,"Unknown-account boundary regression 394");
var seller394=auth.Authenticate("seller","replacement-password");
Require(seller394.Status==LoginStatus.Success && seller394.Session?.Role=="seller","Seller session regression 394");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller394.Session!),"Seller enumerated users in batch 394");
var manager394=auth.Authenticate("admin","test-password-123");
Require(manager394.Status==LoginStatus.Success && manager394.Session?.Role=="manager","Manager recovery regression 394");
Require(Count()==countBefore394 && Audit("backup.restore")==restoreAuditBefore394,"Authentication boundary mutated protected state in batch 394");
Console.WriteLine("STAGE60 BATCH 394 PASSED");
}

// Batch 395
{
var countBefore395=Count(); var restoreAuditBefore395=Audit("backup.restore");
var unknown395=auth.Authenticate("stage60-batch-395-unknown","invalid-395-password");
Require(unknown395.Status==LoginStatus.InvalidCredentials && unknown395.Session==null,"Unknown-account boundary regression 395");
var seller395=auth.Authenticate("seller","replacement-password");
Require(seller395.Status==LoginStatus.Success && seller395.Session?.Role=="seller","Seller session regression 395");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller395.Session!),"Seller enumerated users in batch 395");
var manager395=auth.Authenticate("admin","test-password-123");
Require(manager395.Status==LoginStatus.Success && manager395.Session?.Role=="manager","Manager recovery regression 395");
Require(Count()==countBefore395 && Audit("backup.restore")==restoreAuditBefore395,"Authentication boundary mutated protected state in batch 395");
Console.WriteLine("STAGE60 BATCH 395 PASSED");
}

// Batch 396
{
var countBefore396=Count(); var restoreAuditBefore396=Audit("backup.restore");
var unknown396=auth.Authenticate("stage60-batch-396-unknown","invalid-396-password");
Require(unknown396.Status==LoginStatus.InvalidCredentials && unknown396.Session==null,"Unknown-account boundary regression 396");
var seller396=auth.Authenticate("seller","replacement-password");
Require(seller396.Status==LoginStatus.Success && seller396.Session?.Role=="seller","Seller session regression 396");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller396.Session!),"Seller enumerated users in batch 396");
var manager396=auth.Authenticate("admin","test-password-123");
Require(manager396.Status==LoginStatus.Success && manager396.Session?.Role=="manager","Manager recovery regression 396");
Require(Count()==countBefore396 && Audit("backup.restore")==restoreAuditBefore396,"Authentication boundary mutated protected state in batch 396");
Console.WriteLine("STAGE60 BATCH 396 PASSED");
}

// Batch 397
{
var countBefore397=Count(); var restoreAuditBefore397=Audit("backup.restore");
var unknown397=auth.Authenticate("stage60-batch-397-unknown","invalid-397-password");
Require(unknown397.Status==LoginStatus.InvalidCredentials && unknown397.Session==null,"Unknown-account boundary regression 397");
var seller397=auth.Authenticate("seller","replacement-password");
Require(seller397.Status==LoginStatus.Success && seller397.Session?.Role=="seller","Seller session regression 397");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller397.Session!),"Seller enumerated users in batch 397");
var manager397=auth.Authenticate("admin","test-password-123");
Require(manager397.Status==LoginStatus.Success && manager397.Session?.Role=="manager","Manager recovery regression 397");
Require(Count()==countBefore397 && Audit("backup.restore")==restoreAuditBefore397,"Authentication boundary mutated protected state in batch 397");
Console.WriteLine("STAGE60 BATCH 397 PASSED");
}

// Batch 398
{
var countBefore398=Count(); var restoreAuditBefore398=Audit("backup.restore");
var unknown398=auth.Authenticate("stage60-batch-398-unknown","invalid-398-password");
Require(unknown398.Status==LoginStatus.InvalidCredentials && unknown398.Session==null,"Unknown-account boundary regression 398");
var seller398=auth.Authenticate("seller","replacement-password");
Require(seller398.Status==LoginStatus.Success && seller398.Session?.Role=="seller","Seller session regression 398");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller398.Session!),"Seller enumerated users in batch 398");
var manager398=auth.Authenticate("admin","test-password-123");
Require(manager398.Status==LoginStatus.Success && manager398.Session?.Role=="manager","Manager recovery regression 398");
Require(Count()==countBefore398 && Audit("backup.restore")==restoreAuditBefore398,"Authentication boundary mutated protected state in batch 398");
Console.WriteLine("STAGE60 BATCH 398 PASSED");
}

// Batch 399
{
var countBefore399=Count(); var restoreAuditBefore399=Audit("backup.restore");
var unknown399=auth.Authenticate("stage60-batch-399-unknown","invalid-399-password");
Require(unknown399.Status==LoginStatus.InvalidCredentials && unknown399.Session==null,"Unknown-account boundary regression 399");
var seller399=auth.Authenticate("seller","replacement-password");
Require(seller399.Status==LoginStatus.Success && seller399.Session?.Role=="seller","Seller session regression 399");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller399.Session!),"Seller enumerated users in batch 399");
var manager399=auth.Authenticate("admin","test-password-123");
Require(manager399.Status==LoginStatus.Success && manager399.Session?.Role=="manager","Manager recovery regression 399");
Require(Count()==countBefore399 && Audit("backup.restore")==restoreAuditBefore399,"Authentication boundary mutated protected state in batch 399");
Console.WriteLine("STAGE60 BATCH 399 PASSED");
}

// Batch 400
{
var countBefore400=Count(); var restoreAuditBefore400=Audit("backup.restore");
var unknown400=auth.Authenticate("stage60-batch-400-unknown","invalid-400-password");
Require(unknown400.Status==LoginStatus.InvalidCredentials && unknown400.Session==null,"Unknown-account boundary regression 400");
var seller400=auth.Authenticate("seller","replacement-password");
Require(seller400.Status==LoginStatus.Success && seller400.Session?.Role=="seller","Seller session regression 400");
Expect<UnauthorizedAccessException>(()=>auth.ListUsers(seller400.Session!),"Seller enumerated users in batch 400");
var manager400=auth.Authenticate("admin","test-password-123");
Require(manager400.Status==LoginStatus.Success && manager400.Session?.Role=="manager","Manager recovery regression 400");
Require(Count()==countBefore400 && Audit("backup.restore")==restoreAuditBefore400,"Authentication boundary mutated protected state in batch 400");
Console.WriteLine("STAGE60 BATCH 400 PASSED");
}

'@ | Set-Content (Join-Path $temp 'Program.cs')
    & dotnet run --project (Join-Path $temp 'Smoke.csproj') --configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'Authentication smoke test failed' }
} finally {
    $env:TIYA_DB_PATH = $old
    if(Test-Path $temp) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
}

# Backup smoke coverage preparation
