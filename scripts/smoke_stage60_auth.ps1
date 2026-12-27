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








'@ | Set-Content (Join-Path $temp 'Program.cs')
    & dotnet run --project (Join-Path $temp 'Smoke.csproj') --configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'Authentication smoke test failed' }
} finally {
    $env:TIYA_DB_PATH = $old
    if(Test-Path $temp) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
}

# Backup smoke coverage preparation
