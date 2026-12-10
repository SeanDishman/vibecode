using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using VibeCode.Services;
using VibeCode.UI;

internal static partial class Program
{
    /// <summary>The phone's New chat with "Agent team" on: the desktop creates the chat with its robot already on, as a
    /// click on the robot does, and says so in the reply. Without the flag a chat starts as before. The test process
    /// exits before a new chat gets as far as launching its CLI.</summary>
    private static void VerifyPhoneNewAgentTeam()
    {
        Environment.SetEnvironmentVariable("VIBECODE_CODEX_PATH", Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe"));
        var vm = new MainViewModel();
        var serviceType = typeof(PhoneBridgeService);
        var service = (PhoneBridgeService)Activator.CreateInstance(serviceType, nonPublic: true)!;
        serviceType.GetField("_vm", Flags)!.SetValue(service, vm);
        serviceType.GetField("_ui", Flags)!.SetValue(service, Dispatcher.CurrentDispatcher);
        // A paired phone is making the request: the service acts only for a device it still knows.
        var device = new PhoneDevice { Name = "Fixture phone" };
        ((List<PhoneDevice>)serviceType.GetField("_devices", Flags)!.GetValue(service)!).Add(device);
        var current = serviceType.GetField("_requestDevice", Flags)!.GetValue(service)!;
        current.GetType().GetProperty("Value")!.SetValue(current, device);

        var folder = Path.Combine(_root, "phone-team-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var requestType = serviceType.GetNestedType("Request", BindingFlags.NonPublic)!;
        (int Status, JsonObject Body) NewChat(JsonObject body)
        {
            var request = Activator.CreateInstance(requestType, "POST", "/api/chats/new", new Dictionary<string, string>(),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), body.ToJsonString(), "/api/chats/new")!;
            var task = (Task)serviceType.GetMethod("NewChatAsync", Flags)!.Invoke(service, [request])!;
            PumpUntil(() => task.IsCompleted);
            var response = task.GetType().GetProperty("Result")!.GetValue(task)!;
            return ((int)response.GetType().GetProperty("Status")!.GetValue(response)!,
                JsonNode.Parse((string)response.GetType().GetProperty("Body")!.GetValue(response)!)!.AsObject());
        }

        var team = NewChat(new JsonObject { ["cwd"] = folder, ["provider"] = "codex", ["title"] = "Phone team", ["team"] = true });
        var teamChat = vm.Chats.FirstOrDefault(c => c.BridgeId == team.Body["id"]?.ToString());
        Check($"The phone can start a new agent team: the chat is created with its robot on ({team.Status} {team.Body.ToJsonString()})",
            team.Status == 200 && teamChat is not null && teamChat.AgentTeamMode && team.Body["team"]?.GetValue<bool>() == true);
        // A phone chat starts at once (status "starting"), as it always has; only the robot is new here.
        Check($"The team starts the way the robot click does, with no swarm nobody chose (swarm={teamChat?.AgentTeamSwarmMode}, cwd={teamChat?.Cwd})",
            teamChat is not null && !teamChat.AgentTeamSwarmMode && teamChat.Cwd == folder);

        var plain = NewChat(new JsonObject { ["cwd"] = folder, ["provider"] = "codex", ["title"] = "Phone chat" });
        var plainChat = vm.Chats.FirstOrDefault(c => c.BridgeId == plain.Body["id"]?.ToString());
        Check("Without the switch a phone chat starts as an ordinary chat, as before",
            plain.Status == 200 && plainChat is not null && !plainChat.AgentTeamMode && plain.Body["team"]?.GetValue<bool>() == false);

        int SetControl(string id, bool swarm, bool on)
        {
            var path = "/api/chats/" + id + (swarm ? "/swarm" : "/team");
            var request = Activator.CreateInstance(requestType, "POST", path, new Dictionary<string, string>(),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), new JsonObject { ["on"] = on }.ToJsonString(), path)!;
            var task = (Task)serviceType.GetMethod("SetTeamAsync", Flags)!.Invoke(service, [id, request, swarm])!;
            PumpUntil(() => task.IsCompleted);
            var response = task.GetType().GetProperty("Result")!.GetValue(task)!;
            return (int)response.GetType().GetProperty("Status")!.GetValue(response)!;
        }
        var id = plainChat!.BridgeId;
        Check("The phone requires an active team before enabling swarm", SetControl(id, true, true) == 409);
        Check("Team mode exposes the swarm control on this chat", SetControl(id, false, true) == 200 && plainChat.ShowAgentSwarmToggle);
        Check("The phone can enable and disable its team's swarm", SetControl(id, true, true) == 200
            && plainChat.AgentTeamSwarmMode && SetControl(id, true, false) == 200 && !plainChat.AgentTeamSwarmMode);

        var missing = NewChat(new JsonObject { ["cwd"] = Path.Combine(folder, "not-there"), ["team"] = true });
        Check("A team request for a folder that is not on the PC is refused before any chat is made",
            missing.Status == 400 && vm.Chats.Count(c => c.Cwd.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) == 2);
    }
}
