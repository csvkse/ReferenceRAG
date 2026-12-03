namespace ReferenceRAG.Core.Models;

public sealed record GraphEntityRow(string NodeId, string Title, string Type);
public sealed record GraphAppearanceRow(string DocumentId, string Title, string ConnectorId, string RelativePath);
public sealed record GraphRelationRow(string FromId, string ToId, string Type, GraphEntityRow Neighbor, string Direction, int? Weight);
public sealed record GraphRelationPosition(string FromId, string ToId, string Type);
