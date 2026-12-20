using Ajp.Remote.Protocol;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Core.Lan;

/// <summary>User-facing pt-BR texts for LAN outcomes. Never includes secrets or raw exception data.</summary>
public static class LanSessionMessages
{
    public static string DescribeTermination(string? reason) => reason switch
    {
        null => "Sessão encerrada.",
        "consent_rejected" => "O pedido de acesso foi recusado.",
        "consent_expired" => "A autorização expirou; a sessão foi encerrada.",
        "consent_revoked" or "client_ended" => "O acesso foi encerrado no PC acessado.",
        "operator_ended" => "Quem acessava encerrou a sessão.",
        "consent_invalid" => "A decisão de consentimento era inválida; a sessão foi encerrada.",
        "consent_inactive" => "A autorização deixou de valer durante a negociação; a sessão foi encerrada.",
        "transport_lost" => "A conexão terminou: o outro lado encerrou ou a rede caiu.",
        "connection_lost" => "A conexão com o outro PC terminou: ele encerrou ou a rede caiu.",
        "session_cancelled" or "session_disposed" => "A sessão foi encerrada pelo aplicativo.",
        "peer_error" => "O outro lado encerrou a sessão por erro de protocolo.",
        "capture_failed" => "Não foi possível capturar a tela do cliente; a sessão foi encerrada.",
        "invalid_direction" => "Dados de tela recebidos no sentido proibido; a sessão foi encerrada.",
        "invalid_scope" => "O cliente devolveu um escopo diferente do solicitado; a sessão foi encerrada.",
        "unexpected_message" or "invalid_request" or "invalid_payload" => "Mensagem fora do protocolo recebida; a sessão foi encerrada.",
        "fingerprint_mismatch" or "missing_fingerprint" or "ambiguous_fingerprint" or "unsupported_fingerprint" =>
            "A identidade DTLS não confere com a sinalização autenticada; a sessão foi encerrada.",
        _ => $"Sessão encerrada ({reason})."
    };

    public static string DescribeConnectionFailure(LanConnectionFailure failure) => failure switch
    {
        LanConnectionFailure.AddressNotAuthorized =>
            "Endereço fora da rede local permitida. Use um IP privado (10.x, 172.16–31.x, 192.168.x) ou um hostname que resolva para ele.",
        LanConnectionFailure.HostNotFound => "O nome não foi encontrado na rede local.",
        LanConnectionFailure.ConnectionRefused =>
            "O outro PC não está permitindo pedidos de acesso, ou a porta está diferente.",
        LanConnectionFailure.TimedOut =>
            "O outro PC não respondeu. Confirme se ele permite pedidos de acesso e se o Firewall do Windows libera o DeskLume na rede privada.",
        LanConnectionFailure.FirewallOrNetworkUnavailable =>
            "A rede ou o firewall bloqueou a conexão. O DeskLume não altera o firewall; libere o aplicativo na rede privada.",
        LanConnectionFailure.TlsAuthenticationFailed =>
            "Identidade rejeitada: a impressão digital informada não confere ou o cliente não cadastrou a impressão digital deste técnico.",
        _ => "Falha de conexão LAN."
    };

    public static string DescribeScope(AccessScope scope)
    {
        if (scope == AccessScope.None)
        {
            return "—";
        }

        return (scope.HasFlag(AccessScope.ControlInput), scope.HasFlag(AccessScope.ShareClipboard)) switch
        {
            (true, true) => "Visualizar a tela, controlar mouse/teclado e copiar e colar texto",
            (true, false) => "Visualizar a tela e controlar mouse/teclado",
            (false, true) => "Visualizar a tela e copiar e colar texto",
            _ => "Somente visualizar a tela"
        };
    }
}
