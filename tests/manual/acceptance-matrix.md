# Matriz de aceite — fase 1

Esta matriz separa validações automatizadas executáveis agora de ensaios que exigem
implementações e ambientes de fases posteriores. Uma linha pendente não representa
uma funcionalidade concluída.

| Área | Cenário | Fase mínima | Automação atual | Estado na fase 1 |
|---|---|---:|---|---|
| Consentimento | Rejeição impede captura e input | 1 | `SessionStateMachineTests` | Coberto no domínio; mídia real ainda não existe |
| Consentimento | Controle sem visualização é recusado | 1 | Core e Protocol tests | Coberto |
| Consentimento | Revogação limpa permissões imediatamente | 1 | Core tests | Coberto no domínio |
| Consentimento | Expiração independe do relógio civil | 1 | Core tests com `TimeProvider` controlado | Coberto |
| Protocolo | Envelope grande, versão inválida e payload desconhecido | 1 | Protocol tests | Coberto |
| Protocolo | Replay de `messageId` | 3 | Worker tests | Deve ser coberto no backend; validador C# é deliberadamente stateless |
| LAN | ICE local não possui STUN/TURN externo | 1 | Transport tests | Coberto no contrato |
| LAN | IP e hostname com internet desligada, dois PCs/VMs | 2 | Ensaio de rede Windows | Pendente; listener LAN não foi implementado |
| LAN | Certificado alterado e pin inválido | 2 | Ensaio negativo Windows | Pendente; pareamento TLS não foi implementado |
| WAN | ID inválido e tentativa cross-tenant | 3 | Worker tests | Backend local da fase 1 cobre apenas o que estiver implementado |
| WAN | UDP direto, NAT/CGNAT e fallback TURN | 4 | Ensaio em redes reais | Pendente; não há credenciais nem infraestrutura provisionada |
| Portable | Publicação `win-x64` autocontida sem instalador | 1 | job `portable` da CI | Publicação verificável; execução em VM limpa ainda pendente |
| Portable | Usuário padrão, sem serviço/startup e sem .NET instalado | 5 | Ensaio em VM Windows limpa | Pendente; não declarar validado pela publicação |
| Windows | DPI, UAC/UIPI e secure desktop | 2/5 | Ensaio em hardware/VM Windows | Pendente; secure desktop permanece fora do MVP |

## Evidência exigida nos ensaios manuais

Registrar versão e edição do Windows, tipo de usuário, topologia de rede, internet
desabilitada quando aplicável, resolução/DPI, firewall ativo, comandos utilizados e
resultados observados. Não desabilitar firewall, UAC, Defender ou validação TLS.
