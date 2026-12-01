# SaveVault

[![CI](https://github.com/Merlin262/savevault/actions/workflows/ci.yml/badge.svg)](https://github.com/Merlin262/savevault/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/Merlin262/savevault?label=release)](https://github.com/Merlin262/savevault/releases/latest)
![.NET](https://img.shields.io/badge/.NET-10-512BD4)
![Plataformas](https://img.shields.io/badge/cliente-Windows-0078D6) ![Plataformas](https://img.shields.io/badge/servidor-Linux%20x64%20%7C%20ARM64-FCC624)

**SaveVault** é um serviço auto-hospedado de backup e sincronização de saves de jogos para PC. Ele mantém uma cópia versionada dos saves em um servidor da sua rede local, de forma semelhante ao Steam Cloud, porém independente de loja e com histórico configurável.

Quando um jogo é removido do computador, seus saves permanecem no servidor e são restaurados automaticamente na reinstalação.

## Sumário

- [Recursos](#recursos)
- [Arquitetura](#arquitetura)
- [Requisitos](#requisitos)
- [Instalação](#instalação)
- [Uso](#uso)
- [Funcionamento da sincronização](#funcionamento-da-sincronização)
- [Configuração](#configuração)
- [Armazenamento](#armazenamento)
- [API](#api)
- [Segurança](#segurança)
- [Desenvolvimento](#desenvolvimento)
- [Limitações conhecidas](#limitações-conhecidas)
- [Créditos](#créditos)

## Recursos

- **Cobertura ampla de jogos:** usa o [manifesto do Ludusavi](https://github.com/mtkennerly/ludusavi-manifest), derivado do PCGamingWiki, com a localização dos saves de cerca de 22 mil jogos. O manifesto é atualizado automaticamente uma vez por dia.
- **Detecção automática:** identifica jogos instalados pela Steam, Epic Games e GOG, por pastas definidas pelo usuário e por saves em AppData e Documentos, mesmo sem loja associada. Também captura saves armazenados no registro do Windows (HKCU), comum em jogos Unity.
- **Operação sem intervenção:** um agente na bandeja do sistema faz o backup ao fechar cada jogo e restaura os saves quando um jogo é reinstalado.
- **Armazenamento eficiente:**
  - por padrão, copia apenas arquivos de save (configurações são opcionais);
  - deduplica o conteúdo por SHA-256, entre versões, jogos e máquinas;
  - comprime com Brotli.
- **Histórico de versões:** política de retenção no estilo do restic (últimas *N*, diárias, semanais e mensais), com limpeza automática.
- **Interface web:** consulta dos jogos e versões armazenados e download de qualquer versão em `.zip`.

## Arquitetura

```mermaid
flowchart LR
    subgraph PC["PC (Windows)"]
        Agent["SaveVault.Agent<br/>agente na bandeja"]
        Cli["savevault.exe<br/>linha de comando"]
        Core["SaveVault.Core<br/>manifesto · lojas · varredura · sincronização"]
        Agent --> Core
        Cli --> Core
    end

    subgraph Server["Servidor (Linux, systemd)"]
        Api["SaveVault.Server<br/>API HTTP + interface web"]
        Blobs[("blobs/<br/>conteúdo por SHA-256, Brotli")]
        Snaps[("games/<br/>snapshots por jogo")]
        Api --> Blobs
        Api --> Snaps
    end

    Manifest["Manifesto do Ludusavi<br/>(GitHub)"] -. diário .-> Core
    Core -- "HTTP + X-Api-Key" --> Api
    Releases["Releases do GitHub"] -. "atualização a cada 30 min" .-> Server
```

Cada backup gera um **snapshot**: a lista de arquivos do jogo, com caminho, hash, tamanho e data. O conteúdo de cada arquivo é armazenado uma única vez, identificado pelo hash. Assim, uma versão nova ocupa espaço apenas com os arquivos que de fato mudaram.

Os caminhos são gravados em **forma portável** (por exemplo, `<winAppData>/Estudio/Jogo/save.dat` ou `<base>/Saves/slot1.sav`). Isso permite restaurar em outra máquina, outro usuário do Windows ou outra pasta de instalação.

## Requisitos

| Componente | Requisito |
|---|---|
| Servidor | Linux x64 ou ARM64 com systemd (Debian 12+, Ubuntu 22.04+ ou derivados) |
| Cliente | Windows 10 ou 11 (x64) |
| Rede | Cliente e servidor na mesma rede local (ou conectados por VPN) |
| Compilação a partir do código | .NET 10 SDK |

Os pacotes publicados são autocontidos: não é necessário instalar o .NET no servidor nem no cliente.

## Instalação

### Servidor

Baixe o pacote da arquitetura do servidor (`linux-x64` ou `linux-arm64`) e execute o instalador:

```bash
mkdir -p ~/savevault && curl -fsSL https://github.com/Merlin262/savevault/releases/latest/download/savevault-server-linux-x64.tar.gz | tar -xz -C ~/savevault
```

```bash
cd ~/savevault && sudo ./install.sh
```

O instalador:

1. Cria o usuário de sistema `savevault` e instala a aplicação em `/opt/savevault`.
2. Cria o diretório de dados `/var/lib/savevault`.
3. Gera uma chave de API em `/etc/savevault/savevault.env`.
4. Registra e inicia o serviço `savevault` (systemd, com sandbox) na porta **5780**.
5. Habilita o `savevault-update.timer`, responsável pelas atualizações automáticas.

Ao final, são exibidos o endereço do servidor e a chave de API. Para instalar sem atualização automática, use `SAVEVAULT_NO_AUTO_UPDATE=1 sudo -E ./install.sh`.

### Cliente

1. Baixe `savevault-client-win-x64.zip` da [última release](https://github.com/Merlin262/savevault/releases/latest).
2. Extraia em um diretório permanente, por exemplo `C:\Programas\SaveVault`.
3. Nesse diretório, configure o servidor, teste a conexão e instale o agente:

```powershell
.\savevault.exe config
```

```powershell
.\savevault.exe status
```

```powershell
.\savevault.exe install-agent
```

O agente passa a ser iniciado com o Windows e fica disponível na bandeja do sistema. Para removê-lo, use `savevault uninstall-agent`.

## Uso

Com o agente em execução, nenhuma ação manual é necessária. A linha de comando está disponível para consultas e operações pontuais:

| Comando | Descrição |
|---|---|
| `savevault scan [filtro] [--files]` | Lista os jogos com save neste computador e, com `--files`, os arquivos encontrados. |
| `savevault backup [jogo ...]` | Envia os saves alterados. Sem argumentos, processa todos os jogos. `--force` reenvia mesmo sem alterações. |
| `savevault list` | Lista os jogos armazenados no servidor. |
| `savevault snapshots <jogo>` | Lista as versões armazenadas de um jogo. |
| `savevault restore <jogo>` | Restaura a versão mais recente. Aceita `--snapshot <id>`, `--no-backup` e `--yes`. |
| `savevault delete <jogo>` | Apaga do servidor todas as versões de um jogo e passa a ignorá-lo. Com `--snapshot <id>`, apaga apenas uma versão. Os saves locais não são alterados. |
| `savevault status` | Testa a conexão e exibe o uso de armazenamento do servidor. |
| `savevault config` | Exibe ou altera a configuração do cliente (veja [Configuração](#configuração)). |
| `savevault manifest` | Força a atualização do manifesto do Ludusavi. |
| `savevault agent` | Executa o agente em primeiro plano, útil para diagnóstico. |

Nomes de jogos seguem o manifesto do Ludusavi e aceitam correspondência parcial; quando o termo é ambíguo, as opções são listadas.

```powershell
.\savevault.exe restore "Hades II" --snapshot 20261130-234618-075
```

## Funcionamento da sincronização

| Evento | Ação do agente |
|---|---|
| Inicialização e a cada 30 minutos | Varre todos os jogos e envia o que mudou. Arquivos sem alteração de tamanho e data não são relidos nem enviados. |
| Encerramento de um jogo | Após 15 segundos, faz o backup do jogo e exibe uma notificação. Jogos em execução não são copiados. |
| A cada minuto | Verifica instalações novas e, quando aplicável, restaura os saves. |
| Servidor indisponível | Notifica uma única vez e tenta novamente no ciclo seguinte. |

**Restauração automática.** Ela só acontece quando todas estas condições valem:

- o jogo está instalado e não possui nenhum save local;
- o servidor possui ao menos um snapshot do jogo;
- a máquina nunca sincronizou esse jogo (computador novo ou formatado), **ou** o agente registrou a desinstalação e a reinstalação do jogo.

Um save apagado intencionalmente, sem desinstalar o jogo, não é restaurado; nesse caso, use `savevault restore`.

**Restauração manual.** Antes de sobrescrever, o save local atual é enviado ao servidor como uma nova versão, o que permite desfazer a operação. Esse comportamento pode ser desativado com `--no-backup`.

## Configuração

### Cliente

Arquivo: `%APPDATA%\SaveVault\config.json`. As opções principais também podem ser alteradas com `savevault config`.

| Opção | Padrão | Descrição |
|---|---|---|
| `ServerUrl` | — | Endereço do servidor (`--server`). |
| `ApiKey` | — | Chave de API do servidor (`--key`). |
| `MachineName` | nome do computador | Identificação da máquina nos snapshots (`--machine`). |
| `ScanIntervalMinutes` | `30` | Intervalo da varredura completa (`--interval`). |
| `AutoRestore` | `true` | Restauração automática na reinstalação (`--auto-restore`). |
| `IncludeConfig` | `false` | Inclui arquivos de configuração além dos saves (`--include-config`). |
| `IncludeRegistry` | `true` | Inclui saves armazenados no registro (HKCU). |
| `MaxFileSizeMb` | `512` | Arquivos maiores são ignorados. |
| `MaxGameSizeMb` | `2048` | Jogos com saves maiores são ignorados, com aviso. |
| `ExtraGameRoots` | `[]` | Diretórios em que cada subpasta é um jogo (`--add-root`, `--remove-root`). |
| `IgnoredGames` | `[]` | Jogos excluídos do backup (`--ignore`, `--unignore`). |
| `ManifestMaxAgeHours` | `24` | Validade do cache do manifesto. |

Cache do manifesto, estado de sincronização e log ficam em `%LOCALAPPDATA%\SaveVault\`. Os dois diretórios podem ser redefinidos pelas variáveis `SAVEVAULT_CONFIG_DIR` e `SAVEVAULT_DATA_DIR`.

### Servidor

Arquivo: `/etc/savevault/savevault.env`. Ele é preservado nas atualizações. Após alterá-lo, execute `sudo systemctl restart savevault`.

| Variável | Padrão | Descrição |
|---|---|---|
| `SaveVault__ApiKey` | gerada na instalação | Chave de API (mínimo de 16 caracteres). |
| `ASPNETCORE_URLS` | `http://0.0.0.0:5780` | Endereço e porta de escuta. |
| `SaveVault__DataDir` | `/var/lib/savevault` | Diretório de dados (definido no serviço systemd). |
| `SaveVault__Retention__KeepLast` | `10` | Snapshots mais recentes mantidos. |
| `SaveVault__Retention__KeepDaily` | `14` | Dias com um snapshot mantido. |
| `SaveVault__Retention__KeepWeekly` | `8` | Semanas com um snapshot mantido. |
| `SaveVault__Retention__KeepMonthly` | `12` | Meses com um snapshot mantido. |

O snapshot mais recente de cada jogo nunca é removido pela retenção.

## Armazenamento

```text
/var/lib/savevault/
├── blobs/ab/abcdef….br                     conteúdo dos arquivos (Brotli), nomeado pelo SHA-256
└── games/<chave-do-jogo>/
    ├── game.json                           nome do jogo
    └── snapshots/20261130-234618-075.json  lista de arquivos e hashes da versão
```

- **Deduplicação:** arquivos idênticos são armazenados uma única vez, independentemente de versão, jogo ou máquina de origem.
- **Compressão:** saves em texto ou JSON têm redução expressiva. Em um conjunto real de cinco jogos, 130,6 MB ocuparam 23,4 MB. Saves já comprimidos pelo próprio jogo têm ganho pequeno.
- **Limpeza:** snapshots fora da política de retenção são removidos, junto com os blobs que deixam de ser referenciados.
- **Jogos com saves muito grandes ou numerosos** (por exemplo, com muitos autosaves) podem ser excluídos com `savevault config --ignore "<jogo>"`, ou a retenção pode ser reduzida no servidor.

## API

Todas as rotas em `/api` exigem o cabeçalho `X-Api-Key`.

| Método | Rota | Descrição |
|---|---|---|
| `GET` | `/health` | Verificação de disponibilidade (sem autenticação). |
| `GET` | `/api/stats` | Totais de jogos, snapshots, blobs e espaço ocupado. |
| `POST` | `/api/blobs/missing` | Recebe uma lista de hashes e retorna os ausentes no servidor. |
| `PUT` | `/api/blobs/{hash}` | Envia um blob comprimido com Brotli; o hash do conteúdo é verificado. |
| `GET` | `/api/blobs/{hash}` | Baixa um blob comprimido. |
| `POST` | `/api/snapshots` | Registra um snapshot cujos blobs já foram enviados. |
| `GET` | `/api/games` | Lista os jogos com o snapshot mais recente de cada um. |
| `GET` | `/api/games/{key}/snapshots` | Lista os snapshots de um jogo. |
| `GET` | `/api/games/{key}/snapshots/{id}` | Detalha um snapshot (`id` aceita `latest`). |
| `GET` | `/api/games/{key}/snapshots/{id}/zip` | Baixa um snapshot como `.zip`. |
| `DELETE` | `/api/games/{key}/snapshots/{id}` | Remove um snapshot. |

## Segurança

- Todas as rotas da API exigem chave, comparada em tempo constante. A interface web solicita a chave e a armazena apenas no navegador.
- O servidor valida o hash de cada blob recebido e recusa conteúdo corrompido ou adulterado.
- O cliente rejeita caminhos com `..` e placeholders desconhecidos durante a restauração.
- O serviço systemd é executado com usuário dedicado, sem privilégios adicionais e com escrita restrita ao diretório de dados.
- A comunicação usa HTTP sem TLS e foi projetada para redes locais. Para acesso externo, recomenda-se uma VPN (Tailscale ou WireGuard) em vez de expor a porta à internet.

## Desenvolvimento

```powershell
dotnet test
```

```powershell
$env:SaveVault__ApiKey = "chave-de-desenvolvimento-123"; dotnet run --project src\SaveVault.Server -- --urls http://127.0.0.1:5780
```

```powershell
.\scripts\publish.ps1
```

O último comando gera os pacotes em `dist\client\` e `dist\server-linux-*\`.

Para testar o cliente sem afetar a configuração local, aponte `SAVEVAULT_CONFIG_DIR` e `SAVEVAULT_DATA_DIR` para um diretório temporário.

### Estrutura

| Projeto | Responsabilidade |
|---|---|
| `src/SaveVault.Contracts` | Contratos da API e regras compartilhadas (hash, chave do jogo). |
| `src/SaveVault.Core` | Manifesto, expansão de caminhos, detecção de lojas, varredura, sincronização e agente. |
| `src/SaveVault.Cli` | Linha de comando (`savevault.exe`). |
| `src/SaveVault.Agent` | Aplicação de bandeja que executa o agente. |
| `src/SaveVault.Server` | API, armazenamento, retenção e interface web. |
| `tests/SaveVault.Tests` | Testes de unidade e testes de ponta a ponta com o servidor em memória. |
| `deploy/` | Instalador, serviço systemd e script de atualização. |

## Limitações conhecidas

- Saves no registro HKLM e jogos da Microsoft Store/Xbox (diretórios protegidos) não são suportados.
- A restauração de arquivos localizados na pasta de instalação do jogo (`<base>`) exige que o jogo esteja instalado.
- Os blobs são baixados em memória, um por vez; arquivos de save muito grandes (acima de 1 GB) aumentam o uso de memória durante a restauração.

## Créditos

A localização dos saves vem do manifesto do projeto [Ludusavi](https://github.com/mtkennerly/ludusavi), de [mtkennerly](https://github.com/mtkennerly), distribuído sob a licença MIT e derivado do [PCGamingWiki](https://www.pcgamingwiki.com/).
