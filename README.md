# SaveVault

Backup automático dos **saves dos seus jogos** num servidor de casa, no estilo do Steam Cloud, mas para qualquer jogo e com histórico de versões.
Apagou o jogo do PC? O save continua no servidor e volta sozinho quando você reinstala.

- **Sabe onde fica o save de ~22 mil jogos** usando o [manifesto do Ludusavi](https://github.com/mtkennerly/ludusavi-manifest) (gerado a partir do PCGamingWiki), atualizado automaticamente uma vez por dia.
- **Automático:** um agente na bandeja do Windows faz o backup quando você fecha o jogo e restaura quando você reinstala.
- **Ocupa pouco:** só os arquivos de save (configurações são opcionais), deduplicados por hash SHA-256 (um arquivo igual é guardado uma vez só, mesmo entre versões e PCs) e comprimidos com Brotli. Nos testes, 130 MB de saves ocuparam 23 MB.
- **Histórico:** mantém as 10 últimas versões, mais uma por dia (14 dias), por semana (8) e por mês (12). Tudo configurável.
- **Encontra os jogos sozinho:** Steam, Epic e GOG, pastas extras (ex.: `D:\Jogos`) e jogos que guardam o save no AppData/Documentos mesmo sem loja. Também cobre saves no registro (HKCU), comum em jogos Unity.
- **Página web** no servidor para ver os jogos e baixar qualquer versão como `.zip`.

```
PC (Windows)                                      Notebook (Linux)
┌──────────────────────────────────┐              ┌──────────────────────────────┐
│ SaveVault.Agent (bandeja)        │              │ SaveVault.Server (ASP.NET)   │
│  • manifesto do Ludusavi         │  HTTP + chave│  • blobs/ab/<sha256>.br      │
│  • Steam/Epic/GOG/pastas extras  │ ───────────► │  • games/<jogo>/snapshots/   │
│  • backup ao fechar o jogo       │ ◄─────────── │  • retenção + limpeza        │
│  • restaura ao reinstalar        │              │  • página web + download zip │
│ savevault.exe (linha de comando) │              │  • serviço systemd           │
└──────────────────────────────────┘              └──────────────────────────────┘
```

## Instalação

Os pacotes prontos saem nas [releases](https://github.com/Merlin262/savevault/releases) (veja [CI/CD](#cicd)). Eles são autocontidos: não é preciso instalar o .NET em nenhuma das máquinas. Para gerar localmente, rode `.\scripts\publish.ps1` (precisa do .NET 10 SDK); ele cria `dist\client\` e `dist\server-linux-*\`.

### 1. Servidor (notebook com Debian/Ubuntu)

```bash
mkdir -p ~/savevault && curl -fsSL https://github.com/Merlin262/savevault/releases/latest/download/savevault-server-linux-x64.tar.gz | tar -xz -C ~/savevault
```

```bash
cd ~/savevault && sudo ./install.sh
```

O instalador:
- cria o usuário de serviço `savevault` e instala em `/opt/savevault`;
- guarda os dados em `/var/lib/savevault`;
- gera uma **chave de API** em `/etc/savevault/savevault.env`;
- sobe o serviço `savevault` (systemd, com sandbox) na porta **5780**;
- liga a **atualização automática**: o `savevault-update.timer` instala as novas releases sozinho.

No fim ele mostra o endereço e a chave. Use `SAVEVAULT_NO_AUTO_UPDATE=1 sudo -E ./install.sh` para instalar sem atualização automática.

Configurações do servidor (retenção, porta) ficam em `/etc/savevault/savevault.env`, que as atualizações não tocam:

```bash
SaveVault__Retention__KeepLast=5
SaveVault__Retention__KeepDaily=7
```

Logs: `journalctl -u savevault -f` · atualizações: `journalctl -u savevault-update -n 20`

### 2. Cliente (cada PC com jogos)

Baixe `savevault-client-win-x64.zip` da última release, extraia num lugar fixo (ex.: `C:\Programas\SaveVault`) e, nessa pasta:

```powershell
.\savevault.exe config --server http://IP-DO-NOTEBOOK:5780 --key SUA_CHAVE
```

```powershell
.\savevault.exe status
```

```powershell
.\savevault.exe install-agent
```

Pronto: o agente aparece na bandeja (ícone de escudo) e inicia sozinho junto com o Windows.

## Como funciona o automático

| Quando | O que o agente faz |
|---|---|
| Ao iniciar e a cada 30 min | Varre todos os jogos e envia o que mudou. Se nada mudou, não lê os arquivos nem fala com o servidor. |
| Você **fecha um jogo** | 15 s depois faz o backup dele e mostra uma notificação. Jogos abertos não são copiados no meio da partida. |
| A cada 1 min | Procura jogos **recém-instalados**. Se o jogo não tem save local e o servidor tem, restaura. |
| Servidor fora do ar | Avisa uma vez e tenta de novo no próximo ciclo. |

A restauração automática só acontece quando é seguro:
- o jogo está instalado, sem nenhum save local, e o servidor tem save; **e**
- esta máquina nunca sincronizou esse jogo (PC novo ou formatado), **ou** o agente viu o jogo ser desinstalado e depois reinstalado.

Se você apagar um save de propósito sem desinstalar o jogo, nada é restaurado. Para voltar ele, use `savevault restore`.

Toda restauração manual primeiro **envia o save atual** para o servidor (a menos que você use `--no-backup`), então dá para desfazer.

## Linha de comando

```text
savevault scan [filtro] [--files]          o que existe neste PC (e onde)
savevault backup [jogo ...]                envia (só o que mudou); sem nome = todos
savevault list                             jogos no servidor
savevault snapshots "Hades II"             versões guardadas
savevault restore "Hades II"               volta a última versão
savevault restore "Hades II" --snapshot 20261130-234618-075
savevault config --add-root D:\Jogos       pasta onde cada subpasta é um jogo (sem loja)
savevault config --ignore "Victoria 3"     nunca salvar esse jogo
savevault config --include-config true     incluir arquivos de configuração
savevault manifest                         atualiza o manifesto agora
```

Arquivos no PC:
- Configuração: `%APPDATA%\SaveVault\config.json`. Também dá para editar `MaxFileSizeMb`, `MaxGameSizeMb`, `ScanIntervalMinutes` e `IncludeRegistry`.
- Cache do manifesto, estado e log: `%LOCALAPPDATA%\SaveVault\`

## Espaço em disco

- **Só o necessário:** por padrão entram apenas as regras marcadas como `save` no manifesto. Arquivos maiores que 512 MB e jogos com mais de 2 GB de save são pulados com aviso; ajuste com `MaxFileSizeMb` e `MaxGameSizeMb`.
- **Deduplicação:** cada versão nova só ocupa os arquivos que mudaram.
- **Compressão:** saves de texto/JSON (Stardew Valley, Minecraft) encolhem muito. Saves que o jogo já comprime (Cyberpunk, Divinity) quase não mudam de tamanho.
- **Limpeza:** versões fora da política de retenção são apagadas, e blobs sem uso são removidos.
- Jogos que acumulam muitos autosaves grandes (ex.: Satisfactory, Victoria 3) podem ser ignorados com `--ignore` ou terem a retenção reduzida no `/etc/savevault/savevault.env` do servidor (`SaveVault__Retention__KeepLast=5` etc.).

## CI/CD

| Workflow | Quando | O que faz |
|---|---|---|
| [`ci`](.github/workflows/ci.yml) | push na `main` e pull requests | **Windows:** build com `-warnaserror` e testes xUnit, com resumo e anotações das falhas. **Linux:** publica o servidor, sobe de verdade e checa `/health`, a autenticação e a página web, e roda `shellcheck` nos scripts de deploy. |
| [`release`](.github/workflows/release.yml) | tag `v*` | Roda o `ci` inteiro. Se passar, gera os pacotes do servidor (`linux-x64`, `linux-arm64`, já testados subindo) e do cliente (`win-x64`) e cria a release no GitHub. |

**Publicação no servidor (CD):** o notebook fica na sua rede de casa e o GitHub não consegue alcançá-lo. Por isso o deploy é *pull*: a cada 30 min o `savevault-update.timer` consulta a última release, baixa o pacote da arquitetura do notebook e reinicia o serviço. Se a versão nova não responder em `/health` em 30 s, a anterior volta, e a versão quebrada não é tentada de novo até sair outra release. Dados e chave ficam fora de `/opt/savevault` e nunca são tocados.

Para publicar uma versão:

```powershell
git tag v0.2.0
```

```powershell
git push origin v0.2.0
```

Em até ~30 min o servidor está atualizado. Para forçar agora: `sudo systemctl start savevault-update`.

O repositório precisa ser **público** para o servidor baixar as releases sem token. Se o nome do repositório for outro, defina `SAVEVAULT_REPO=dono/nome` no `savevault-update.service`.

## Segurança

- Toda a API exige o cabeçalho `X-Api-Key`. A página web pede a chave e a guarda no navegador.
- O tráfego é HTTP puro: pensado para a **rede de casa**. Para acessar de fora, use uma VPN (Tailscale/WireGuard) em vez de abrir a porta no roteador.
- O servidor confere o hash de cada arquivo recebido e recusa conteúdo corrompido.
- O cliente recusa caminhos com `..` ao restaurar.

## Desenvolvimento

```powershell
dotnet test
```

```powershell
$env:SaveVault__ApiKey = "chave-de-desenvolvimento-123"; dotnet run --project src\SaveVault.Server -- --urls http://127.0.0.1:5780
```

Para testar o cliente sem mexer na sua configuração real, use as variáveis `SAVEVAULT_CONFIG_DIR` e `SAVEVAULT_DATA_DIR` apontando para uma pasta temporária.

| Projeto | Papel |
|---|---|
| `SaveVault.Contracts` | DTOs e regras compartilhadas (hash, chave do jogo) |
| `SaveVault.Core` | Manifesto, expansão de caminhos, detecção de lojas, varredura, sincronização, agente |
| `SaveVault.Cli` | `savevault.exe` |
| `SaveVault.Agent` | Ícone na bandeja que roda o agente |
| `SaveVault.Server` | API, armazenamento, retenção, página web |
| `SaveVault.Tests` | Testes de unidade e de ida e volta (servidor em memória) |

Limitações conhecidas:
- Saves no HKLM e jogos da Microsoft Store/Xbox (pastas protegidas) não são cobertos.
- A restauração de arquivos que ficam na pasta do jogo (`<base>`) precisa do jogo instalado.
- O download é feito em memória, arquivo por arquivo; saves gigantes (>1 GB por arquivo) usam bastante RAM.

O manifesto é do projeto [Ludusavi](https://github.com/mtkennerly/ludusavi), licença MIT.
