namespace AiCs.Domain.Users.Events;

public sealed record ProtectedPayload(int Version, string Nonce, string Ciphertext, string Tag);
