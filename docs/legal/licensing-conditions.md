# Condições de licenciamento de terceiros

Data da decisão: 2026-11-29. Origem: ADR 0001, opção A, aprovada pelo responsável pelo produto.

> Este documento registra uma decisão de produto e não é parecer jurídico. O texto do EULA abaixo é um **rascunho** e precisa de revisão jurídica antes de qualquer distribuição.

## SIPSorcery 10.0.17

- **Licença:** BSD-3-Clause, com a restrição adicional da seção 2 da licença da tag v10.0.17 (<https://github.com/sipsorcery-org/sipsorcery/blob/v10.0.17/LICENSE.md>). A licença não é homologada pela OSI.
- **Escopo de distribuição aprovado:** somente o Brasil.
- **Pacotes permitidos:** `SIPSorcery`, com a versão fixada no lock file e referenciado apenas por `Ajp.Remote.Transport`.
- **Pacotes proibidos:** `SIPSorceryMedia.FFmpeg`, que é LGPL-2.1 e cuja cláusula 10 pode conflitar com a restrição adicional.
- **SBOM:** declarar `LicenseRef-SIPSorcery-BSD-3-Clause-with-restriction`, não `BSD-3-Clause`.
- **Avisos de terceiros:** o pacote distribuído deve conter o texto integral da licença da tag.

## Rascunho de cláusula para o EULA

> **Componentes de terceiros e restrição territorial.** Este software inclui o componente SIPSorcery, licenciado sob termos BSD-3-Clause com restrição adicional de uso, cujo texto integral acompanha a distribuição. O software é licenciado exclusivamente para uso no território brasileiro. É vedado usar, modificar ou distribuir o software em Israel e nos Territórios Ocupados, assim como utilizá-lo de forma contrária à restrição adicional da licença do componente.

## Verificação antes de cada release

1. O lock file de `Ajp.Remote.Transport` contém apenas a versão aprovada.
2. Nenhum projeto referencia `SIPSorceryMedia.FFmpeg`.
3. O SBOM e o arquivo de avisos de terceiros contêm a licença integral.
4. A revisão jurídica do EULA está registrada.
