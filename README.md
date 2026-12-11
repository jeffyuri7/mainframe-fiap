# Placa · a demonstração da aula 4

O **Placa** é o sistema de veículos de um órgão de trânsito estadual **fictício**: o cadastro, os débitos, o licenciamento, as transferências e as multas rodam num **mainframe** há 30 anos (CICS, Db2, COBOL e um lote noturno em JCL), e em volta cresceram o app do cidadão, a consulta da polícia na blitz, os arquivos das prefeituras e o cadastro nacional. Os dados são fictícios (2.000 veículos, 30.000 multas, gerados com semente fixa). Com ele, você refaz as demonstrações da aula 4 (Mainframe como Componente Arquitetural): estragar uma peça, ligar a decisão e ver o efeito no painel.

**O mainframe é simulado** num serviço em **C# (.NET 10)**: não há licença da IBM para uma aula, e o Hercules só rodaria o MVS 3.8j, sem Db2, MQ nem API. O que a simulação imita, com os nomes e os formatos do z/OS, é o que a aula discute: o **limite de tarefas do CICS**, a **COMMAREA** em EBCDIC com **COMP-3**, o **copybook** como contrato, o **z/OS Connect** (nos dois sentidos), o **z/OSMF** (os data sets e os jobs por REST), o **JES** com o spool e o **lote** com commit, checkpoint e RESTART. O resto é de verdade: o PostgreSQL faz o papel do Db2, o **RabbitMQ** faz o papel do IBM MQ e **a cópia de leitura é outro PostgreSQL**, que um CDC mantém lendo o log do primeiro.

| Peça | O que é |
|---|---|
| **mainframe** (o serviço `Placa.Mainframe`) | O z/OS simulado, num processo: **o CICS** com **4 tarefas** ao mesmo tempo (a escala da demonstração) e uma fila de espera por ordem de chegada; as transações **DEB1** (débitos, 15 ms de CPU), **POL1** (a consulta da polícia, 8 ms, espera um lock por até 2 s), **LIC1** (licenciamento, 250 ms), **TRF1** (transferência) e **TRF2** (a resposta do cadastro nacional); **o z/OS Connect** em **:18481**; **o z/OSMF** em **:18482**; o **gateway** da COMMAREA crua em :18483 (o caminho do adaptador feito à mão, só na rede interna); **o JES** com os programas do lote (PLMVALID, PLMAPLIC, PLMRELAT) e a gestão em :18489 (o painel liga as decisões por ela). |
| **PostgreSQL** (`postgres:16-alpine`) | O "Db2": veículos, débitos, multas, licenciamentos, transferências, o checkpoint do lote e os arquivos já processados. A consulta da polícia lê com `SELECT … FOR SHARE` e `lock_timeout` de 2 s, para esperar a linha que o lote travou como o Db2 espera com *cursor stability* (o PostgreSQL, com MVCC, não bloquearia uma leitura comum); o timeout vira o **SQLCODE −911**. |
| **RabbitMQ** (`rabbitmq:3.13-management-alpine`) | A fila, **no lugar do IBM MQ**: as filas `PLACA.LICENCIAMENTO`, `CADNAC.PEDIDO` e `PLACA.CADNAC.RESPOSTA`, com mensagens persistentes, a expiração por mensagem (as vencidas vão para `PLACA.EXPIRADAS`, para contar) e o request-reply com `reply_to` e `correlation_id`. A tela dele fica em http://localhost:18472 (usuário e senha: `placa`). |
| **copia** (`postgres:16-alpine`) | **A cópia de leitura**: um segundo banco, só com o que o app lê (os veículos e os débitos). Ninguém grava nela além do CDC. |
| **cdc** (o serviço `Placa.Cdc`) | **O CDC** (*change data capture*): lê o **log do "Db2"** (a decodificação lógica do WAL do PostgreSQL, com o plug-in `test_decoding`, e um *slot* de replicação; por isso o `postgres` sobe com `wal_level=logical`), e não as tabelas, e aplica cada transação confirmada na cópia, na ordem, **3 s depois** (`CDC_ATRASO_MS` no `docker-compose.yml`; o atraso fica visível de propósito). Na partida, faz a carga inicial da cópia. Em **:18485**, a leitura do app pela cópia, fora do CICS: `GET /app/v1/veiculos/{placa}` (o veículo, os débitos, o total e `copia_atras_ms`). No Db2 de verdade, quem faz isso é uma ferramenta como o IBM InfoSphere Data Replication, lendo o log do Db2 for z/OS. |
| **externos** (o serviço `Placa.Externos`) | Os outros sistemas: **a vistoria (ECV)**, por REST (`GET /vistorias/{placa}`, 150 ms; "lenta": 8 s), e **o cadastro nacional**, que lê `CADNAC.PEDIDO` e responde na fila que o pedido indicou, com o CorrelId = o MsgId do pedido (300 ms; "lento": 6 s). |
| **painel** | Em http://localhost:8084. O diagrama do Placa, igual ao dos slides de versão (fora do mainframe, o mainframe, os outros sistemas e a faixa do custo), o atraso da cópia de leitura, a consulta da polícia (5 por segundo, sempre), o app no pico, o dia do mainframe (o R4HA), os botões de cada ao vivo e o log do que foi chamado por REST. |

**Por que o RabbitMQ, e não o IBM MQ:** a imagem de desenvolvedor do IBM MQ tem a licença *IBM MQ Advanced for Developers* (L-GWLM-M6WVZU), que permite o uso para desenvolvimento e teste unitário na máquina de um desenvolvedor; uma aula para uma turma não é isso. E a imagem não tem versão arm64 (o Mac com Apple Silicon). Os conceitos que a aula usa são os do MQ: a mensagem persistente, a fila de resposta (o ReplyToQ), o CorrelId e a expiração. **O syncpoint do MQ** (o pedido gravado no Db2 e a mensagem posta na fila na mesma unidade de trabalho, o *two-phase commit* coordenado pelo CICS) **fica só no desenho**: aqui, a TRF1 grava e publica em sequência.

## O código

```
Placa.slnx
src/
  Placa.Plataforma   o que as peças usam por baixo: o EBCDIC (CCSID 037), o COMP-3, o leitor de copybook (copybooks/*.cpy),
                     a massa de dados, o "Db2" (PostgreSQL ou memória) e a fila (RabbitMQ ou memória)
  Placa.Mainframe    o CICS, as transações, o z/OS Connect, o gateway da COMMAREA, o z/OSMF, o JES e os programas do lote
  Placa.Externos     a ECV (REST) e o cadastro nacional (fila)
  Placa.Cdc          o CDC (lê o log do "Db2": o WAL do PostgreSQL, ou o log do banco em memória) e a cópia de leitura
  Placa.Painel       o painel: o diagrama, as cargas (a polícia e o pico), o dia do R4HA e os botões
  Placa.Local        o plano B: tudo num processo, com o banco, a fila e a cópia em memória
tests/Placa.Tests    os testes (xUnit)
jcl/MULTAS.jcl       o JCL do lote, o mesmo que o painel envia
insomnia/            a coleção do Insomnia: o z/OS Connect, o z/OSMF e a leitura pela cópia
```

Os copybooks ficam em `src/Placa.Plataforma/copybooks/` (DEB1, POL1, LIC1, TRF1 e o ECVLAUDO, o leiaute da resposta da vistoria). O z/OS Connect simulado **lê o copybook** para converter a COMMAREA em JSON e de volta, e para gerar o OpenAPI (`GET http://localhost:18481/placa/openapi.json`).

## O que instalar

| Ferramenta | Para quê | Conferir |
|---|---|---|
| **Docker** (Docker Desktop no Mac e no Windows) | subir o Placa com as peças de verdade | `docker info` |
| **.NET 10 SDK**, opcional | rodar os testes e o plano B, sem Docker (`./local.sh`) | `dotnet --version` (10.x) |
| um terminal **bash** | os scripts (`.sh`) | `bash --version` |
| **Insomnia**, opcional | chamar o z/OS Connect e o z/OSMF à mão (`insomnia/`) | |

- **Mac e Linux:** o terminal de sempre.
- **Windows:** use o **WSL 2** (Ubuntu), com o Docker Desktop integrado ao WSL (*Settings → Resources → WSL integration*), e clone o repositório **dentro** do WSL.

## Subir e parar

Pré-requisito: o Docker no ar e as portas **8084**, **18472**, **18481**, **18482** e **18485** livres. Elas não colidem com as das demonstrações das outras aulas (8080, 8081, 8083, 8085 e 15672), então o Placa pode subir com outra no ar.

```bash
./subir.sh                 # constrói a imagem do .NET (na primeira vez) e sobe tudo; abre o painel
NAO_ABRIR=1 ./subir.sh     # o mesmo, sem abrir o navegador
./parar.sh                 # para tudo e apaga os contêineres; o banco e as filas voltam ao estado inicial
```

**A primeira subida precisa de uma rede sem bloqueio:** ela baixa as imagens do .NET (`mcr.microsoft.com/dotnet/sdk:10.0` e `aspnet:10.0`), do PostgreSQL e do RabbitMQ, e o `dotnet publish` baixa os pacotes do NuGet (Npgsql, Dapper e RabbitMQ.Client). Com as imagens já baixadas, a subida levou **17 s** (o RabbitMQ é o mais lento).

### Plano B, sem Docker

```bash
./local.sh                 # ou: dotnet run --project src/Placa.Local -c Release
```

Precisa só do .NET 10 SDK (e dos pacotes do NuGet, que a primeira compilação baixa). Sobe o mesmo painel em http://localhost:8084, num processo só, com as mesmas portas. **Ctrl+C** para parar. O que muda:
- **o banco é a memória**: o lote trava a linha do veículo (o dono do lock) até o commit, e a polícia espera por até 2 s, como no PostgreSQL; o rollback desfaz pelo diário;
- **a fila é a memória**: a expiração, o CorrelId e os leitores são os mesmos; não há a tela do RabbitMQ (o painel mostra a profundidade das filas);
- **a cópia de leitura é a memória**: o banco em memória guarda um log das transações confirmadas (o commit do lote, o licenciamento, o zerar), e o CDC lê esse log, com o mesmo atraso de 3 s (`CDC_ATRASO_MS=1000 ./local.sh` muda);
- os números são praticamente os mesmos (tabela abaixo).

## O painel

- **O diagrama, por versão:** os botões **v1 a v6**, no cabeçalho, mostram **o mesmo desenho dos slides v1 a v6**, com o que está rodando **dentro das peças**: o **CICS** mostra as **4 tarefas** (pintadas pela transação que as ocupa) e quantos pedidos esperam uma; o **MQ** (a caixa "Fila (MQ)", e "IBM MQ" a partir do v4), a profundidade de cada fila; o **lote**, o job, a barra e a hora (a janela vai até as 6h); o **Db2**, as linhas presas pelo lote; a **polícia**, o p95; a **ECV** e o **cadastro nacional**, o tempo de resposta; e a **faixa do custo**, o texto do slide e a CPU de agora. A borda azul marca a peça nova da versão; a vermelha, o problema do momento (a ECV ou o cadastro lentos, o p95 da polícia acima de 1 s, alguém esperando uma tarefa, as linhas presas, o abend). **O desenho não diz o que é simulado** (nem .NET, nem PostgreSQL, nem RabbitMQ): a tabela "O que o desenho mostra e a demonstração não roda", abaixo, diz o que é só desenho (o syncpoint do MQ, por exemplo). **A cópia de leitura** mostra o atraso de agora: "em dia", ou quantas mudanças estão a caminho e há quantos segundos (depois de **zerar tudo**, a carga de ~3.780 linhas aparece ali por 3 s). **Cada botão de ao vivo sobe o desenho até a versão do bloco dele** (o 1.5 fica no v1; o 3.5 e o 3.6, no v3; o 4.6, no v4; o 5.6, no v5) e nunca desce; o **zerar tudo** não muda a versão. A versão fica guardada no navegador: para começar do início, clique em **v1**.
- **Os gráficos:** à esquerda, **a polícia**: 5 consultas por segundo (POL1), o p95 com a linha de 1 s e as falhas; à direita, **o app no pico** (o p95 do licenciamento) ou **o dia do mainframe** (o MSU por hora e a média de 4 horas, o R4HA).
- **Os botões**, um grupo por ao vivo, na ordem dos slides: **1.5**, **3.5**, **3.6**, **4.6** e **5.6**, mais o **2.4**, extra (não foi mostrado em aula; veja abaixo). As abas embaixo mostram o resultado: **Cópia** (o atraso do CDC e a leitura antes e depois do licenciamento), **Débito** (o dump da COMMAREA), **Transferências**, **Pico** e **Lote** (o JCL, o status e o spool). O **log** mostra cada chamada REST que o painel fez (o método, a URL, o status e o tempo).
- **zerar tudo** volta ao começo: o banco recarregado, as filas vazias, sem jobs, a ECV e o cadastro rápidos, sem timeout no requester e o abend do lote armado.

## As demonstrações da aula 4 (medidas num MacBook com Docker Desktop)

### 1.5 · O lote às 14h (o R4HA)

**O dia do mainframe** desenha o MSU de cada hora (o online, com o pico às 11h e às 14h) e a **média móvel de 4 horas** (o R4HA), que é o que a IBM cobra no modelo mensal. Com o lote à 1h, o pico da média é o do online; com o lote às 14h (o "vamos rodar de dia para acabar antes"), ele soma ao pico do online e **o pico do R4HA sobe**, e com ele a conta do mês. **O dia é ilustrativo**: os MSU são números redondos para mostrar a forma da curva, não de uma máquina real.

### 2.4 · A cópia de leitura (extra)

**Não foi mostrado em aula**: para quem quiser ver o CDC rodando. **Licenciar pelo mainframe e ler pela cópia** pega uma placa com o licenciamento atrasado (PLA0A04, depois PLA0A13, PLA0A22…), lê pela cópia (2025), licencia pelo z/OS Connect (a LIC1 grava no "Db2", que passa a dizer 2026), lê pela cópia logo depois (**ainda 2025**) e continua lendo a cada 0,25 s até a cópia mostrar 2026. A aba **Cópia** mostra cada passo com o tempo. Medido: o "Db2" confirmou em **0,3 s**; a cópia chegou em **3,4 s** no Docker e **3,3 s** no plano B (os 3 s do atraso, mais a leitura do log a cada 0,1 s). **É o "alguns segundos atrás" do slide**: até lá, o app mostra o dado de antes.

À mão: `curl -s localhost:18485/app/v1/veiculos/PLA0A04` (a leitura pela cópia, com `copia_atras_ms`) e `curl -s localhost:18485/gestao/estado` (o CDC: as transações a caminho, as aplicadas, o atraso). Para mudar o atraso: `curl -s -X POST localhost:18485/gestao/atraso -H 'content-type: application/json' -d '{"ms":10000}'`.

**O lote também passa pela cópia:** com o COMMIT=500 (o 5.6), o CDC leu **62 transações do lote** e aplicou **~26.560 mudanças** (as 30.000 multas mexem em ~430 veículos por commit; quando a mesma linha muda várias vezes na transação, o CDC aplica só a última imagem); o zerar, antes, foi uma transação de 3.782 mudanças. A cópia ficou **~3 s atrás** durante o job inteiro e, no fim, **igual ao "Db2"** (2.000 veículos, 142.646 pontos, R$ 5.311.804,64). O rollback de um commit que não aconteceu não chega à cópia: o CDC só lê transações confirmadas.

### 3.5 · O app fala com o mainframe: o copybook ao lado do JSON

**Consultar os débitos de PLA1C21** faz a chamada do app, `GET /placa/v1/veiculos/PLA1C21/debitos` no z/OS Connect (o JSON), e lê a mesma transação por dentro, pelo gateway de transações (a COMMAREA, decodificada com o copybook). A aba **Débito** mostra uma tabela: cada campo da COMMAREA, com o PIC e o valor como o programa deixou (o texto com os espaços do fim, os zeros à esquerda, o sinal e a vírgula), e, na mesma linha, o que ele virou no JSON:

| No copybook | Como o programa deixou | No JSON |
|---|---|---|
| `DEB1-PLACA X(7)` | `'PLA1C21'` | vem do caminho: …/veiculos/PLA1C21 |
| `DEB1-RETORNO 9(2)` | `00` | fora do corpo: decide o status pelas regras (200) |
| `DEB1-RENAVAM 9(11)` | `40127874109` | `"renavam": 40127874109` |
| `DEB1-PROPRIETARIO X(30)` | `'FABIO LIMA'` +20 espaços | `"proprietario": "FABIO LIMA"` |
| `DEB1-QTD-DEBITOS 9(2)` | `04` | `"qtd_debitos": 4` |
| `DEB1-VALOR S9(7)V99 COMP-3` (o CRED) | `-0000087,30` | `"valor": -87.3` |
| `DEB1-DEBITO (5)` | reservado, não vale (QTD = 04) | fora da lista |

O app soma **R$ 1.600,95** (o crédito já vem negativo). **Uma placa que não existe** (PLA9Z99): o `DEB1-RETORNO` volta `01`, e a API responde **404** (`{"erro": "placa não encontrada"}`).

Embaixo da tabela, a aba mostra **as regras de resposta da API**, com a que valeu destacada. O retorno é um código de negócio do programa (que não sabe de HTTP); quem decide o status é a API, e o corpo do erro é **texto fixo do mapeamento**, não um campo da COMMAREA:

| Se | Status | O corpo |
|---|---|---|
| `DEB1-RETORNO = 00` | 200 | os campos da DEB1-RESPOSTA, mapeados |
| `DEB1-RETORNO = 01` | 404 | `{"erro": "placa não encontrada"}` |
| qualquer outro | 500 | `{"erro": "a DEB1 devolveu um retorno que a API não conhece"}` |

As regras ficam num lugar só (`src/Placa.Plataforma/RegrasDeResposta.cs`): o z/OS Connect simulado as usa para responder, o OpenAPI as publica (o 404 e o 500 dos débitos) e o painel as mostra.

O gateway de transações (a COMMAREA crua, em EBCDIC) continua no serviço: é por ele que o painel lê a COMMAREA, e os testes do EBCDIC e do COMP-3 o exercitam.

### 3.6 · O mainframe chama para fora: a vistoria lenta

**ECV lenta (8 s)** e **4 transferências**: as 4 tarefas do CICS ficam presas na TRF1, esperando a vistoria (o API requester **sem timeout**), e a consulta da polícia, que não tem nada com isso, espera por uma tarefa: o p95 dela vai a **~8 s** (no Docker: 7.991 ms; no plano B: ~7,5 s). Com o timeout de **500 ms** no requester e mais 4 transferências: elas terminam como **"PENDENTE: VISTORIA NAO RESPONDEU"** e a polícia espera **~490 ms** (no Docker: 493 ms; no plano B: ~460 ms).

### 4.6 · O pico do licenciamento: síncrono × pela fila

O pico: **20 pedidos de licenciamento por segundo durante 30 s** (os finais de placa 1 no último dia), cada um com 250 ms de CPU numa das 4 tarefas, enquanto a polícia consulta 5 por segundo.

| | Síncrono (o app chama a LIC1) | Pela fila (o app põe o pedido; 2 leitores) |
|---|---|---|
| A polícia (p95) | sobe sem parar, até **~7,8 s** | **~13 ms** o tempo todo |
| O app (p95) | sobe até **~8,5 s** | **1 a 2 ms** (a resposta 202) |
| Esperando uma tarefa do CICS | até **159** pedidos | 0 |
| A fila | — | até **363** mensagens; 60 s depois do início, 450 dos 601 já licenciados |

**Pela fila, os 2 leitores ocupam só 2 das 4 tarefas**: a polícia sempre tem as outras 2. O app recebe **202** (o pedido foi aceito, o licenciamento vem depois) e a fila esvazia no ritmo do mainframe (~8 por segundo). É o *queue-based load leveling*: **o limite de tarefas e o ritmo dos leitores são o modelo da demonstração**, não um número da IBM.

**Extra · a resposta que chega tarde:** **Cadastro nacional lento** (6 s) e **10 transferências**. O pedido vale 4 s na fila: **9 pedidos vencem na fila** antes de o cadastro lê-los (o RabbitMQ os põe em `PLACA.EXPIRADAS`) e **1 é respondido tarde**. Depois de 5 s sem resposta, a varredura marca a transferência como **"SEM RESPOSTA: REENVIAR"**. A resposta que chega depois, sem ninguém esperando, é contada como **órfã**.

### 5.6 · O lote das multas, por REST (o z/OSMF)

A aba **Lote** faz o que um orquestrador faria pelo z/OSMF, e o log mostra cada chamada: **gravar o arquivo** (`GET /zosmf/restfiles/ds?dslevel=…`, `POST /zosmf/restfiles/ds/PLACA.MULTAS.D261202` para alocar, `PUT` com os 30.002 registros de 80 posições), **submeter** o JCL (`PUT /zosmf/restjobs/jobs`, que devolve **201** com o jobid), **consultar o status** a cada 1 s (`GET /zosmf/restjobs/jobs/MULTAS/JOB00101`) e, no fim, **ler o spool** (`…/files` e `…/files/{n}/records`). O lote cai a 70% com o **abend SB37** (acabou o espaço do arquivo de saída); depois, **3 · Recomeçar (RESTART=STEP020)**. Os dois jeitos de submeter: **sem checkpoint** (COMMIT=0) e **com checkpoint** (COMMIT=500).

| | COMMIT=0 (um commit só, no fim) | COMMIT=500 (commit e checkpoint a cada 500) |
|---|---|---|
| Linhas presas na hora | as 2.000 (todos os veículos com multa) | de 100 a 280 por vez |
| A polícia durante o lote | p95 de 2 s a 10 s, com falhas (**−911**) | p95 de 10 a 15 ms (picos de 200 a 300 ms) |
| O abend, às 03:53 | **desfaz tudo** (não havia commit) | desfaz só o que não tinha commit; checkpoint no registro **20.500** |
| O recomeço | do zero: termina às **08:13**, **ESTOUROU A JANELA** | do registro 20.501 (9.500 registros, 20 commits): termina às **05:29**, **DENTRO DA JANELA** |

No Docker, os mesmos horários e o mesmo checkpoint do plano B. A polícia durante o COMMIT=0: o p95 sobe de 2 s (aos 6.000 registros) a ~10 s, com 10 a 15 falhas por janela de 3 s; com COMMIT=500, de 10 a 15 ms, com picos de ~200 ms.

**O relógio da madrugada:** o lote começa à 1h e a janela fecha às 6h; os 30.000 registros levam 4 horas simuladas (~24 s de verdade); o operador leva 15 min para reagir ao abend.

## Os números medidos

| Ao vivo | Docker | Plano B |
|---|---|---|
| 3.5 o total dos débitos de PLA1C21 (o crédito negativo) | 1.600,95 | 1.600,95 |
| 3.6 a polícia, sem timeout × com 500 ms | 7.991 ms × 493 ms | ~7.500 ms × ~460 ms |
| 4.6 síncrono: a polícia (p95) | ~7,8 s | ~7 s |
| 4.6 síncrono: esperando uma tarefa (máximo) | 159 | 105 |
| 4.6 pela fila: a polícia (p95) | ~13 ms | ~10 ms |
| 4.6 pela fila: a fila (máximo) | 363 | ~353 |
| 4.6 extra: expiradas na fila / órfãs / sem resposta | 9 / 1 / 10 | 9 / 1 / 10 |
| 5.6 COMMIT=0: fim do recomeço | 08:13 (estourou) | 08:13 (estourou) |
| 5.6 COMMIT=500: checkpoint no abend; fim do recomeço | 20.500; 05:29 (dentro) | 20.500; 05:29 (dentro) |

## O z/OS Connect e o z/OSMF à mão (Insomnia)

Importe `insomnia/insomnia-placa.json` no Insomnia (Import → From File). São quatro pastas: **o z/OS Connect** (o OpenAPI, o copybook, a DEB1, a POL1, a LIC1 síncrona e pela fila), **o requester** (a TRF1), **o z/OSMF** (sem o header CSRF, que dá 403; listar e ler os data sets; submeter o JCL; o status; o spool; o RESTART) e **a cópia de leitura** (o veículo e os débitos pela cópia, o estado do CDC e o atraso). Depois de submeter, copie o `jobid` da resposta para a variável `jobid` do ambiente.

O mesmo pelo terminal:

```bash
curl -s localhost:18481/placa/v1/veiculos/PLA1C21/debitos
curl -s -H 'X-CSRF-ZOSMF-HEADER: x' 'localhost:18482/zosmf/restfiles/ds?dslevel=PLACA.*'
curl -s -X PUT -H 'X-CSRF-ZOSMF-HEADER: x' -H 'Content-Type: text/plain' --data-binary @jcl/MULTAS.jcl localhost:18482/zosmf/restjobs/jobs
```

O arquivo das prefeituras precisa existir antes do submit (**1 · Gravar o arquivo**, no painel); sem ele, o STEP010 termina com RC 12.

## O que é simulado

- **O mainframe inteiro** é um serviço .NET. As mensagens do JES (`IEF403I`, `IEF142I`, `IEF202I`, `IEF272I`, `IEF450I`, `IEF404I`), os formatos do retcode (`CC 0000`, `ABEND SB37`) e os documentos JSON do z/OSMF (o job, a lista de saídas do spool, a lista de data sets, os erros com `category`, `rc`, `reason` e `message`) imitam os do z/OS; **não são a saída de um z/OS de verdade**. O JCL entendido é pequeno: o cartão JOB com `RESTART=`, `EXEC PGM=` com `PARM=` e `COND=(4,LT)`, e `DD DSN=`.
- **O limite de tarefas do CICS** é **4**, na escala da demonstração (num CICS de verdade, o limite é configurado e passa de centenas). A CPU de cada transação é um tempo de espera, não um cálculo.
- **O z/OS Connect** lê os copybooks em tempo de execução; o de verdade gera o serviço e o OpenAPI antes, com as ferramentas dele. **O z/OSMF não autentica**: só exige o header `X-CSRF-ZOSMF-HEADER` (qualquer valor), como o de verdade exige; o de verdade também pede usuário e senha (ou certificado) e checa no RACF.
- **O EBCDIC** é o CCSID 037 (um dos que a IBM lista para o Brasil, ao lado do 1140).
- **O Db2** é o PostgreSQL (no plano B, a memória). O SQLCODE −911 é o nome que a demonstração dá ao timeout de lock do PostgreSQL (o `55P03`).
- **O dia do R4HA** é ilustrativo (veja o 1.5).
- **O abend SB37** é provocado a 70% do arquivo, uma vez (o botão **falha a 70%** arma de novo). O JCL tem o DD `SAIDA` (o arquivo novo do STEP020, `DISP=(NEW,CATLG,DELETE)`, `SPACE=(TRK,(50,10))`), que é onde o espaço acaba; no recomeço, o painel envia o `SPACE` maior (`(500,100)`), como o operador faria. O JES simulado só registra o DD: o espaço não é calculado.

## O que o desenho mostra e a demonstração não roda

| Peça do desenho | Na demonstração |
|---|---|
| **Os terminais 3270** dos atendentes | **não rodam**: o painel não tem tela verde |
| **O z/OS Connect como provider** (v3) | **roda** (simulado): as APIs em :18481, geradas dos copybooks |
| **O z/OS Connect como requester** com timeout (v3) | **roda** (simulado): a TRF1 chama a ECV; o timeout é o botão do 3.6 |
| **O IBM MQ** com o canal para o cadastro nacional (v4) | **o RabbitMQ**: as filas, a persistência, o request-reply e a expiração rodam; **os canais do MQ entre dois gerenciadores de filas não** (o cadastro nacional lê a mesma instância) |
| **O syncpoint**: gravar no Db2 e pôr na fila numa unidade de trabalho (v4) | **só no desenho**: a TRF1 grava e publica em sequência |
| **A cópia de leitura** (CDC) dos débitos para o app (v2, v3 e v6) | **roda**: um segundo PostgreSQL, que o CDC mantém lendo o log (o WAL) do "Db2", 3 s atrás; o app lê por ela em :18485 (o botão extra do 2.4). Os ao vivo do 3.5 em diante continuam lendo os débitos pelo z/OS Connect, que é o que eles mostram. |
| **O z/OSMF** com o orquestrador do lote (v5) | **roda** (simulado): o painel faz o papel do orquestrador |
| **O commit a cada N, o checkpoint e o RESTART** (v5) | **rodam**: o PLMAPLIC e o JES simulados, sobre o PostgreSQL |
| **O Parallel Sysplex** e os vários LPARs | **não rodam**: o mainframe é um processo |
| **O zIIP** (o processador que não entra na conta do MSU) | **não roda**: está no conceito |

## Se algo der errado

| Sintoma | O que fazer |
|---|---|
| `O Docker não está rodando` | Abra o Docker Desktop, ou use o plano B (`./local.sh`). |
| A primeira subida falha ao baixar as imagens ou os pacotes | A rede bloqueia o `mcr.microsoft.com`, o Docker Hub ou o NuGet: use outra rede, ou o plano B. |
| A porta 8084 está ocupada | O plano B (ou o Docker) já está no ar: feche um deles (`lsof -i :8084`). |
| O painel diz que o mainframe não responde | Espere ~5 s depois da subida (o RabbitMQ é o último a ficar pronto); se continuar: `docker compose logs mainframe painel`. |
| No 5.6, o STEP010 terminou com RC 12 | O arquivo não foi gravado: **1 · Gravar o arquivo** antes de **2 · Submeter**. |
| No 5.6, o STEP010 terminou com RC 8 | O arquivo já foi processado (o lote terminou antes): **zerar tudo**, **1 · Gravar o arquivo** e submeter de novo. |
| O lote não caiu | O abend dispara uma vez: **falha a 70%** arma de novo (ou **zerar tudo**). |
| A cópia de leitura diz **CDC fora do ar** ou **CDC: esperando o Db2** | O CDC sobe depois do mainframe e tenta de novo a cada segundo; se continuar: `docker compose logs cdc`. Um `postgres` sem `wal_level=logical` dá erro ao criar o slot: `docker compose up -d --force-recreate postgres cdc`. |
| Quero começar do zero | **zerar tudo**, ou `./parar.sh` e `./subir.sh`. |

## Os testes

```bash
dotnet test
```

**23 aprovados** (~28 s), com xUnit: as regras de resposta dos débitos (o retorno 00, 01 e outro → 200, 404 e 500); o EBCDIC (o `0` é `F0`), o COMP-3 (1.234,56 e −87,30 em bytes; o sinal ignorado; o meio byte inválido é o S0C7), o copybook DEB1 (157 bytes; o `OCCURS DEPENDING ON`; a ida e a volta pelo JSON), o limite de 4 tarefas do CICS, a fila (a mensagem vencida é descartada e contada; a resposta leva o MsgId do pedido no CorrelId), a unidade de trabalho (o rollback desfaz as multas e o checkpoint sem commit), o arquivo das prefeituras (80 posições; o trailer) e **o lote inteiro** com COMMIT=500 (cai, recomeça do checkpoint, termina dentro da janela e recusa o mesmo arquivo de novo), que leva ~25 s, e **o CDC** (as linhas do `test_decoding`, inclusive o TRUNCATE e o UPDATE que muda a chave; a cópia que mostra o licenciamento só depois do atraso; o commit do lote que chega à cópia e o rollback que não chega).
