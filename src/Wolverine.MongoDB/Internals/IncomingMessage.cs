using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Wolverine.Runtime.Serialization;

namespace Wolverine.MongoDB.Internals;

public class IncomingMessage
{
    public IncomingMessage() { }

    public IncomingMessage(Envelope envelope, string id)
    {
        Id = id;
        EnvelopeId = envelope.Id;
        Status = envelope.Status;
        OwnerId = envelope.OwnerId;
        ExecutionTime = envelope.ScheduledTime?.ToUniversalTime();
        Attempts = envelope.Attempts;
        Body = envelope.Status == EnvelopeStatus.Handled ? [] : EnvelopeSerializer.Serialize(envelope);
        MessageType = envelope.MessageType!;
        ReceivedAt = envelope.Destination?.ToString();
        KeepUntil = envelope.KeepUntil;
    }

    [BsonId] public string Id { get; set; } = string.Empty;
    [BsonElement("envelopeId")] [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid EnvelopeId { get; set; }
    [BsonElement("status")] [BsonRepresentation(BsonType.String)] public EnvelopeStatus Status { get; set; } = EnvelopeStatus.Incoming;
    [BsonElement(MongoConstants.OwnerIdElement)] public int OwnerId { get; set; }
    [BsonElement("executionTime")] [BsonRepresentation(BsonType.DateTime)] public DateTimeOffset? ExecutionTime { get; set; }
    [BsonElement("attempts")] public int Attempts { get; set; }
    [BsonElement("body")] public byte[] Body { get; set; } = [];
    [BsonElement("messageType")] public string MessageType { get; set; } = string.Empty;
    [BsonElement("receivedAt")] public string? ReceivedAt { get; set; }
    [BsonElement("keepUntil")] [BsonRepresentation(BsonType.DateTime)] public DateTimeOffset? KeepUntil { get; set; }

    /// <summary>
    /// The minimal envelope for a document that stores no body: identity, message type and destination.
    /// </summary>
    internal static Envelope BodylessEnvelope(Guid id, string? messageType, string? receivedAt) => new()
    {
        Id = id,
        MessageType = messageType,
        Destination = receivedAt != null ? new Uri(receivedAt) : null,
        Data = []
    };

    public Envelope Read()
    {
        Envelope envelope;
        if (Body is null || Body.Length == 0)
        {
            envelope = BodylessEnvelope(EnvelopeId, MessageType, ReceivedAt);
        }
        else
        {
            envelope = EnvelopeSerializer.Deserialize(Body);
        }

        envelope.Id = EnvelopeId;
        envelope.OwnerId = OwnerId;
        envelope.Status = Status;
        envelope.Attempts = Attempts;
        envelope.ScheduledTime = ExecutionTime;
        envelope.KeepUntil = KeepUntil;
        return envelope;
    }
}
