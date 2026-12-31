using System.Text.Json.Serialization;

namespace PoproshaykaBot.Core.Chat.AutomaticMessages;

public sealed class AutomaticMessageSettings
{
    public bool ImportedLegacyRules { get; set; }
    public bool TimersEnabled { get; set; }
    public Guid? FarewellCommandRuleId { get; set; }
    public List<AutomaticMessageRule> Rules { get; set; } = [];

    [JsonIgnore]
    public AutomaticMessageRule? FarewellCommandRule => Rules.Find(rule =>
        rule.Id == FarewellCommandRuleId && rule.Trigger == AutomaticMessageTrigger.ViewerFarewell);
}
