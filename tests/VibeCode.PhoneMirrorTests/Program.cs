using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using VibeCode.Services;

// Exercise the published immutable transcript shape without constructing the desktop or touching user data.
const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
var mirror = (PhoneBridgeMirror)RuntimeHelpers.GetUninitializedObject(typeof(PhoneBridgeMirror));
typeof(PhoneBridgeMirror).GetField("_gate", hidden)!.SetValue(mirror, new object());
var field = typeof(PhoneBridgeMirror).GetField("_chats", hidden)!;
var chats = (IDictionary)Activator.CreateInstance(field.FieldType)!;
field.SetValue(mirror, chats);
var chatType = typeof(PhoneBridgeMirror).GetNestedType("ChatMirror", BindingFlags.NonPublic)!;
var chat = Activator.CreateInstance(chatType, nonPublic: true)!;
void Set(string name, object value) => chatType.GetField(name)!.SetValue(chat, value);
Set("Summary", "{\"id\":\"fixture\"}");
Set("Detail", "{}");
Set("Version", 3);
Set("Items", new List<string> { "{\"k\":\"user\",\"t\":\"first\"}", "{\"k\":\"assistant\",\"t\":\"last\"}" });
Set("Changes", new List<(int Version, int MinIndex)> { (1, 0), (2, 1), (3, 2) });
Set("Full", true);
chats["fixture"] = chat;
var checks = 0;
void Require(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }
JsonNode Read(int version) => JsonNode.Parse(mirror.MessagesJson("fixture", version)!)!;

var initial = Read(-1);
Require(initial["base"]!.GetValue<int>() == 0 && initial["items"]!.AsArray().Count == 2, "Initial snapshot must include every mirrored row.");
var restarted = Read(80);
Require(restarted["base"]!.GetValue<int>() == 0 && restarted["items"]!.AsArray().Count == 2,
    "A client from a previous server lifetime must receive a full transcript, not an empty tail.");
var streaming = Read(1);
Require(streaming["base"]!.GetValue<int>() == 1 && streaming["items"]!.AsArray().Count == 1, "Streaming updates must replace the changed suffix.");
var detailOnly = Read(2);
Require(detailOnly["base"]!.GetValue<int>() == 2 && detailOnly["items"]!.AsArray().Count == 0, "Detail-only updates must retain the transcript.");
Require(mirror.MessagesJson("fixture", 3) is null, "Current clients should long poll.");
Require(mirror.MessagesJson("missing", -1) is null, "Unknown chats must not return another transcript.");

// A question's options reach the phone with their descriptions, as a parallel array that is blank where none was given.
var question = new VibeCode.UI.PermItem { RequestId = "question", ToolName = "AskUserQuestion", Input = new JsonObject() };
var entry = new VibeCode.UI.QuestionEntry { Question = "Which store?" };
entry.Options.Add(new VibeCode.UI.QuestionOption { Label = "Memory", Description = "Fast, lost on restart" });
entry.Options.Add(new VibeCode.UI.QuestionOption { Label = "Redis" });
question.Questions.Add(entry);
var permJson = (string)typeof(PhoneBridgeMirror).GetMethod("PermJson", BindingFlags.Static | BindingFlags.NonPublic)!
    .Invoke(null, new object[] { question })!;
var asked = JsonNode.Parse(permJson)!["questions"]![0]!;
Require(asked["options"]!.AsArray().Count == 2 && asked["descs"]!.AsArray().Count == 2, "Every option must have a description slot.");
Require(asked["descs"]![0]!.GetValue<string>() == "Fast, lost on restart" && asked["descs"]![1]!.GetValue<string>() == "",
    "Option descriptions must reach the phone, blank where the agent gave none.");
// Every row carries the desktop's cross-chat order, so the phone can show a team or swarm as one conversation.
var withOrder = typeof(PhoneBridgeMirror).GetMethod("WithOrder", BindingFlags.Static | BindingFlags.NonPublic)!;
var serialize = typeof(PhoneBridgeMirror).GetMethod("Serialize", BindingFlags.Static | BindingFlags.NonPublic)!;
string Ordered(VibeCode.UI.ItemVm item) => (string)withOrder.Invoke(null, new object[]
    { ((IEnumerable<string>)serialize.Invoke(null, new object[] { item, -1 })!).Single(), item })!;
var earlier = new VibeCode.UI.TextItem { Text = "first reply" };
var later = new VibeCode.UI.TextItem { Text = "second reply" };
var firstRow = JsonNode.Parse(Ordered(earlier))!;
var secondRow = JsonNode.Parse(Ordered(later))!;
Require(firstRow["k"]!.GetValue<string>() == "assistant" && firstRow["t"]!.GetValue<string>() == "first reply"
    && firstRow["at"] is null, "Ordering must leave the row as it was, with no history time on a live row.");
Require(secondRow["seq"]!.GetValue<long>() > firstRow["seq"]!.GetValue<long>(), "Later rows must carry a later sequence.");
var history = new VibeCode.UI.TextItem { Text = "from history" };
typeof(VibeCode.UI.ItemVm).GetProperty("HistoryTime", BindingFlags.Instance | BindingFlags.NonPublic)!
    .SetValue(history, (DateTimeOffset?)DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000));
Require(JsonNode.Parse(Ordered(history))!["at"]!.GetValue<long>() == 1_700_000_000_000,
    "A row from saved history must carry when it was written, which a team's merged view orders it by.");

// A visualization reference is private-use delimiters around JSON; the phone gets a line naming it instead.
var visual = new VibeCode.UI.TextItem
{
    Text = "Drag the slider.\n\n\uE200visualize\uE202{\"path\":\"C:/x/pulse-width-modulation.html\"}\uE201",
};
var visualText = JsonNode.Parse(Ordered(visual))!["t"]!.GetValue<string>();
Require(!visualText.Any(c => c is >= '\uE000' and <= '\uF8FF')
    && visualText == "Drag the slider.\n\nVisualization: Pulse Width Modulation (open it in VibeCode on the PC)",
    "A reply's visualization reference must reach the phone as a readable line, not as boxes.");
Console.WriteLine($"PASS: {checks} phone transcript mirror regression checks; no desktop initialization or real user data.");
