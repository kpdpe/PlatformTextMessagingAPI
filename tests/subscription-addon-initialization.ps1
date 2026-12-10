$ErrorActionPreference = 'Stop'
$source = Get-Content (Join-Path $PSScriptRoot '../../PlatformLibrary/SubscriptionModel/SubscriptionOperation.cs') -Raw
$start = $source.IndexOf('        public static async Task<SubscriptionActivity> CreateNewIfNotExistSubscriptionActivityAsync(')
$end = $source.IndexOf('        public static async Task<long> CheckIfEmailUsageExceedAllowanceAsync(', $start)
if ($start -lt 0 -or $end -lt 0) { throw 'Cannot locate initializer' }
$method = $source.Substring($start, $end - $start)
$dir = Join-Path $env:TEMP ('subscription-init-check-' + [guid]::NewGuid())
New-Item -ItemType Directory -Path $dir | Out-Null
[IO.File]::WriteAllText((Join-Path $dir 'Check.csproj'), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>')
$harness = @'
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
class Program {
  static async Task Main() {
    var now = DefaultValue.UtcNow();
    foreach (var status in new[]{"carted","inactive","canceled","pending","expired"}) {
      Test.Reset(new Item { StatusState=status, AddOnMenuItemID="missing" });
      await Test.CreateNewIfNotExistSubscriptionActivityAsync("org","2026-10",null);
      Assert(Test.Applied.Count==0, status+" ignored without catalog lookup");
    }
    foreach (var item in new[]{new Item { StartOn=now.AddDays(1) },new Item { EndOn=now },new Item { EndOn=now.AddDays(-1) }}) {
      Test.Reset(item);
      await Test.CreateNewIfNotExistSubscriptionActivityAsync("org","2026-10",null);
      Assert(Test.Applied.Count==0,"future/expired active entry ignored");
    }
    Test.Reset(new Item { AddOnMenuItemID="valid", PurchasedUnitQuantity=7 });
    await Test.CreateNewIfNotExistSubscriptionActivityAsync("org","2026-10",null);
    Assert(Test.Applied.Count==1 && Test.Applied[0]==7,"active purchase applied once with purchased quantity");
    await Test.CreateNewIfNotExistSubscriptionActivityAsync("org","2026-10",null);
    Assert(Test.Applied.Count==1,"existing activity does not refill allowance");
    Test.Reset(new Item { AddOnMenuItemID="missing" });
    bool failed=false;
    try { await Test.CreateNewIfNotExistSubscriptionActivityAsync("org","2026-10",null); }
    catch (InvalidOperationException) { failed=true; }
    Assert(failed,"genuine active missing catalog entry remains visible");
  }
  static void Assert(bool ok,string message) { if(!ok) throw new Exception(message); Console.WriteLine("PASS: "+message); }
}
interface ILambdaContext {}
class SubscriptionActivity {}
class SubscriptionAddOnItem {
 public string StatusState="active", AddOnMenuItemID="valid";
 public DateTime StartOn=DefaultValue.UtcNow().AddDays(-1);
 public DateTime? EndOn;
 public long PurchasedUnitQuantity=1;
}
class Item : SubscriptionAddOnItem {}
static class DefaultValue { public static DateTime UtcNow()=>new DateTime(2026,10,27,0,0,0,DateTimeKind.Utc); }
static class FormatValue {
 public static bool IsNull(object x)=>x==null;
 public static bool NotNull(object x)=>x!=null;
 public static bool NotEmptyValue(string x)=>!string.IsNullOrWhiteSpace(x);
 public static string GetYearMonth()=>"2026-10";
}
static class StatusStateType {
 public enum Type { Active,Other }
 public static Type StringToStatus(string x)=>x=="active"?Type.Active:Type.Other;
}
static class Test {
 static SubscriptionActivity activity;
 static List<SubscriptionAddOnItem> items;
 public static List<long> Applied=new();
 public static void Reset(SubscriptionAddOnItem item) { activity=null; items=new(){item}; Applied.Clear(); }
 static Task<SubscriptionActivity> GetSubscriptionActivityAsync(string a,string m,ILambdaContext c)=>Task.FromResult(activity);
 static Task<string> CreateSubscriptionActivityAsync(string a,string m,ILambdaContext c) { activity=new(); return Task.FromResult("created"); }
 static Task<List<SubscriptionAddOnItem>> GetSubscriptionAddOnItemsAsync(string a,ILambdaContext c)=>Task.FromResult(items);
 static Task AdjustSubscriptionAddOnsAsync(string a,string id,long quantity,ILambdaContext c) {
   if(id=="missing") throw new InvalidOperationException("Missing catalog entry");
   Applied.Add(quantity); return Task.CompletedTask;
 }
// ACTUAL_METHOD
}
'@
[IO.File]::WriteAllText((Join-Path $dir 'Program.cs'), $harness.Replace('// ACTUAL_METHOD', $method))
dotnet run --project (Join-Path $dir 'Check.csproj') --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Subscription initialization checks failed' }
