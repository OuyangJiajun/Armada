internal sealed record Endpoint(string Address, int Port, string[] Allowed, string CertificateSha256,
    string AdmiralHome, string Tenant);
