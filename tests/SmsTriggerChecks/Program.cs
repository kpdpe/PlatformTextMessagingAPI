using ScanPay.CRMService;
using ScanPay.DataModel.Model;
using ScanPay.TextMessagingService;
using ScanPay.Utility.Model;
using Newtonsoft.Json.Linq;

int checks = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception(name); Console.WriteLine("PASS: " + name); checks++; }
void Reject(Action action, string name) { try { action(); } catch (ResponseStatusException) { Check(true, name); return; } throw new Exception(name); }
SmsTriggerRule Rule(string body = "Hello {{first_name}}") => new() { Enabled = true, TemplateName = "Greeting", Body = body };
Check(SmsTriggerSettings.Catalog().Length == 27, "Full canonical Email trigger catalog is represented");
Check(SmsTriggerSettings.Supported.Count == 20, "Only implemented event paths can activate");
SmsTriggerSettings.Validate(new() { ["birthday"] = Rule() });
Check(true, "Valid SMS trigger accepted");
SmsTriggerSettings.Validate(new());
Check(true, "All triggers can be disabled");
Reject(() => SmsTriggerSettings.Validate(new() { ["open_account"] = Rule() }), "Unimplemented event is rejected");
Reject(() => SmsTriggerSettings.Validate(new() { ["birthday"] = Rule(" ") }), "Blank message rejected");
Reject(() => SmsTriggerSettings.Validate(new() { ["birthday"] = Rule("{{unknown}}") }), "Unsupported token rejected");
Reject(() => SmsTriggerSettings.Validate(new() { ["birthday"] = Rule(new string('a', 1601)) }), "Oversize message rejected");
Check(CRMTriggerType.StringToType("pledge_lapsed_urgent") == CRMTriggerType.Type.PledgeLapsedUrgent, "Urgent pledge uses its own processor");
Check(SmsTriggerDispatcher.Personalize("{{ first_name }} {{organization_name}}", new() { FirstName = "$1" }, "Org") == "$1 Org", "Personalization treats contact values literally");
var id = TextMessagingService.TriggerMessageID("org:dev", "birthday:2026-10-11", "+15551234567");
Check(id == TextMessagingService.TriggerMessageID("org:dev", "birthday:2026-10-11", "+15551234567"), "Retries reuse message identity");
Check(id != TextMessagingService.TriggerMessageID("other:dev", "birthday:2026-10-11", "+15551234567"), "Message identity separates tenants");
Check(id != TextMessagingService.TriggerMessageID("org:prod", "birthday:2026-10-11", "+15551234567"), "Message identity separates environments");
Check(id != TextMessagingService.TriggerMessageID("org:dev", "birthday:2026-10-12", "+15551234567"), "New occurrence gets a new message identity");
try { CrmAccessPolicy.Identity(new JObject()); throw new Exception("Missing auth accepted"); }
catch (ResponseStatusException) { Check(true, "Unverified trigger settings caller rejected"); }
var added = SmsSenderSettings.Apply(Array.Empty<string>(), "add", " Team ");
Check(added.SequenceEqual(new[] { "Team" }), "Signature add trims and saves its literal value");
Reject(() => SmsSenderSettings.Apply(added, "add", "team"), "Case-insensitive duplicate signature rejected");
Reject(() => SmsSenderSettings.Apply(added, "add", " "), "Blank signature rejected");
Reject(() => SmsSenderSettings.Apply(added, "add", new string('a', 101)), "Long signature rejected");
Reject(() => SmsSenderSettings.Apply(added, "add", "a\nb"), "Multiline signature rejected");
Check(SmsSenderSettings.Apply(added, "delete", "Team").Count == 0, "Last signature can be deleted");
Reject(() => SmsSenderSettings.Apply(added, "delete", "Missing"), "Missing signature deletion rejected");
var senderSettings = new ScanPay.Organization.Model.OrganizationSettings();
senderSettings.BusinessSettingsTable[SmsSenderSettings.Key] = added;
var restored = Newtonsoft.Json.JsonConvert.DeserializeObject<ScanPay.Organization.Model.OrganizationSettings>(Newtonsoft.Json.JsonConvert.SerializeObject(senderSettings))!;
Check(SmsSenderSettings.Read(restored).SequenceEqual(added), "Signature list survives settings serialization");
Console.WriteLine($"All {checks} SMS trigger checks passed.");
