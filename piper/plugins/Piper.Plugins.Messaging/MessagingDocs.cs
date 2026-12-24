using System.Text;
using Piper.Binding;
using Piper.Plugins;

namespace Piper.Plugins.Messaging;

/// <summary>
/// <c>piper doc</c>'s messages page: each <c>messages</c> block's commands and events, with where each goes (its queue or
/// topic, and an event's key), its fields, and the consumers handling it; then each <c>consumer</c>, with what it handles.
/// </summary>
public sealed partial class MessagingPlugin
{
    public void Document(PluginAnalysis analysis)
    {
        var consumers = analysis.Expansions.Select(e => e.Data).OfType<ConsumerData>().ToList();
        var records = analysis.Program.Types.OfType<RecordSymbol>().ToList();
        var messages = new Dictionary<string, Message>();

        foreach (var expansion in analysis.Expansions.Where(e => e.Data is MessagesData))
        {
            var data = (MessagesData)expansion.Data!;
            var text = new StringBuilder();
            if (data.Documentation is { } documentation)
                text.Append(documentation.Trim()).Append("\n\n");
            foreach (var message in data.Messages)
            {
                messages.TryAdd(message.Name.Text, message);
                text.Append($"### {(message.Command ? "command" : "event")} {message.Name.Text}\n\n");
                if (message.Documentation is { } about)
                    text.Append(about.Trim()).Append("\n\n");
                text.Append(message.Command
                    ? $"- **Sent to** the queue `{message.Destination}`, for one receiver\n"
                    : $"- **Published to** the topic `{message.Destination}`, for every subscriber{(message.Key is { } key ? $", in order per `{key.Text}`" : "")}\n");
                var record = records.FirstOrDefault(r => expansion.Result.Any(x => ReferenceEquals(x, r.Declaration)) && r.Name == message.Name.Text);
                if (record is not null)
                    text.Append($"- **Fields:** {(record.Fields.IsEmpty ? "none" : string.Join(", ", record.Fields.Select(f => $"`{f.Name}: {f.Type}`")))}\n");
                var handlers = consumers.Where(c => c.Handles.Any(h => h.Text == message.Name.Text)).Select(c => c.Name.Text).ToList();
                text.Append($"- **Handled by:** {(handlers.Count == 0 ? "no consumer in this program" : string.Join(", ", handlers))}\n\n");
            }
            analysis.Document(OperatorPage.Messages, data.Name.Text, text.ToString());
        }

        foreach (var consumer in consumers)
        {
            var text = new StringBuilder();
            if (consumer.Documentation is { } documentation)
                text.Append(documentation.Trim()).Append("\n\n");
            text.Append("A consumer, handling:\n\n");
            foreach (var handle in consumer.Handles)
            {
                text.Append(messages.TryGetValue(handle.Text, out var message)
                    ? $"- `{handle.Text}`, from the {(message.Command ? "queue" : "topic")} `{message.Destination}`\n"
                    : $"- `{handle.Text}`\n");
            }
            analysis.Document(OperatorPage.Messages, $"{consumer.Name.Text} (consumer)", text.ToString());
        }
    }
}
