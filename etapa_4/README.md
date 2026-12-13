# Etapa 4

Nesta etapa a bancada passou a funcionar como um sistema completo: o firmware se comunica com todos os componentes, o motor se referencia sem chave de fim de curso e o programa do computador conduz o ensaio e grava os resultados. O código está em [`hardware/firmware`](hardware/firmware) e [`software/PainelTeste`](software/PainelTeste), o protocolo em [`Protocolo.md`](Protocolo.md) e as referências [n] em [`Referencias.md`](Referencias.md).

## Desenvolvimento

### 1. Comunicação entre os componentes

A Figura 1 mostra as ligações do ESP32-S3 [1], cada uma na interface definida pelo fabricante:

- **Computador:** USB nativa [2], com uma mensagem JSON por linha. Todo comando recebe confirmação (`ack`). A telemetria vai em duas linhas, de 5 Hz (força, posição e travas) e de 1 Hz (o restante), e cada linha da placa leva uma soma de verificação (`ck`) para que o programa descarte as corrompidas.
- **I2C:** dois INA226 [3] medem os barramentos de 24 V e 5 V, e o BME280 [4], lido pela API da Bosch [5], mede temperatura e umidade. Só uma tarefa usa o barramento, o que evita acessos simultâneos.
- **ADS1232 [6]:** interface serial própria, com 24 pulsos para os bits e um 25º que encerra a leitura, correção encontrada na Etapa 3. A tara é feita com o motor desligado, porque energizado ele perturba a célula.
- **LED e botões:** o WS2812D é acionado pelo periférico RMT [7], sem ocupar o processador, e os botões, com filtro RC de 1 ms, são lidos a cada 10 ms.

Exemplo de comando recusado:

```json
{"cmd":"mover","para":60000,"sps":800}
{"ack":"mover","ok":false,"err":"acima do limite superior","ck":"1403"}
```

<p align="center">
  <img src="assets/comunicacoes.svg" alt="Diagrama das ligações do ESP32-S3" width="900"><br>
  <em>Figura 1 – Ligações entre o ESP32-S3 e os componentes da placa.</em>
</p>

### 2. Comunicação driver → motor

O TMC2209 [8] recebe a configuração pela UART e os passos pelos pinos STEP, DIR e EN, e avisa pelo DIAG quando o motor encontra um batente (Figura 2).

<p align="center">
  <img src="assets/driver_motor.svg" alt="Cadeia do ESP32-S3 ao fuso" width="900"><br>
  <em>Figura 2 – Do microcontrolador ao anteparo de deslocamento.</em>
</p>

**Configuração.** Pela UART de fio único, o firmware define 1/16 de passo, o modo silencioso StealthChop2, as correntes e o limiar de detecção de batente. O driver descarta sem aviso quadros com CRC errado, e um micropasso perdido faria o eixo andar o dobro. Por isso o valor é lido de volta e reescrito até cinco vezes, e sem essa confirmação o programa não inicia o ensaio.

**Biblioteca do driver.** Como não havia biblioteca do TMC2209 pronta para o ESP-IDF, a classe `Tmc2209Uart` foi desenvolvida com auxílio de IA (Claude, da Anthropic), a partir do datasheet e com a biblioteca TMCStepper [9] como referência para o formato dos quadros, o CRC8 e os valores iniciais dos registradores. Antes de ir para a placa, foi conferida em teste no computador: em 675 sequências de configuração, com correntes de 50 a 1170 mA, gerou os mesmos bytes que a TMCStepper, e a leitura foi testada com um driver simulado, com resposta correta, CRC errado e sem resposta.

**Passos.** Os pulsos de STEP saem de uma interrupção de timer [10], que também conta a posição, e a tarefa do eixo ajusta a velocidade em rampa a cada 5 ms, até 2,5 mm/s. Parado, o motor é desligado, pois energizado alterava a leitura da força; o fuso T8, autotravante, mantém a posição.

**Referenciamento.** Não há chave de fim de curso: o anteparo de deslocamento vai contra o batente do lado do motor e o StallGuard4 do driver detecta o travamento pela carga nas bobinas (Figura 3, à esquerda). A detecção só é armada depois que o ajuste automático do StealthChop2 estabiliza, pois antes disso dispararia em falso. Detectado o batente, o motor recua 400 passos e marca o zero. Hoje a carga com o eixo livre é 270 e o disparo ocorre abaixo de 206 (Figura 7). A ciclagem (Figura 3, à direita) repete o movimento do ensaio para conferir o protetor.

<p align="center">
  <img src="assets/estados_firmware.svg" alt="Máquina de estados das rotinas do eixo" width="900"><br>
  <em>Figura 3 – Rotinas do eixo no firmware.</em>
</p>

### 3. Implementação do software

O programa foi escrito em C# (.NET 10), com interface em Avalonia [11], padrão MVVM [12] e porta serial pela classe `SerialPort` [13]; a organização do código está em [`software/README.md`](software/README.md). A Figura 4 mostra as etapas do ensaio. O botão Iniciar só é liberado com a placa conectada, as posições gravadas, o micropasso confirmado, a célula calibrada e o ambiente na faixa (17 °C a 27 °C, umidade até 85 %).

<p align="center">
  <img src="assets/estados_ensaio.svg" alt="Etapas do ensaio no programa" width="900"><br>
  <em>Figura 4 – Etapas do ensaio no programa.</em>
</p>

Cada medição segue a Figura 5: o eixo afasta o protetor, a célula é tarada com o prato vazio e o protetor é devolvido. A tara fica no meio do ciclo porque, no início da medição, o protetor ainda está apoiado. A chegada à posição de medição é a liberação, de onde a norma conta os 120 s até a leitura [14]; o atraso da telemetria, de até 200 ms, fica dentro da tolerância de ±5 s.

<p align="center">
  <img src="assets/ciclo_medicao.svg" alt="Ciclo de uma medição" width="900"><br>
  <em>Figura 5 – Ciclo de uma medição.</em>
</p>

Por padrão o ensaio tem 5 amostras de 12 medições. Em cada amostra o programa calcula média, desvio padrão, mínimo e máximo, e o resultado vai para um arquivo CSV.

As telas seguem a ANSI/ISA-101 [15]: fundo cinza, tons neutros e âmbar só para desvios, com força, temperatura, umidade e posição sempre no topo. A tela de operação conduz o ensaio (Figura 6), a de bancada mostra o diagnóstico (Figura 7) e a de ajustes reúne calibração, posições, correntes e parâmetros (Figura 8).

<p align="center">
  <img src="assets/tela_operacao.png" alt="Tela de operação" width="900"><br>
  <em>Figura 6 – Tela de operação, na identificação do ensaio.</em>
</p>

<p align="center">
  <img src="assets/tela_bancada.png" alt="Tela de bancada" width="900"><br>
  <em>Figura 7 – Tela de bancada.</em>
</p>

<p align="center">
  <img src="assets/tela_ajustes.png" alt="Tela de ajustes" width="900"><br>
  <em>Figura 8 – Tela de ajustes.</em>
</p>

### 4. Implementação do firmware

O firmware foi desenvolvido sobre o ESP-IDF 5.4 [16], o framework oficial da Espressif, com FreeRTOS [17]. O acesso ao hardware usa os drivers do próprio ESP-IDF: USB Serial/JTAG [2], I2C [18], UART [19], RMT [7], GPTimer [10] e memória não volátil [20]. As mensagens JSON usam a biblioteca ArduinoJson [21], que, apesar do nome, é C++ padrão e não depende do framework Arduino. A compilação usa o PlatformIO [22], conforme [`hardware/README.md`](hardware/README.md).

São sete tarefas (Tabela 1). O núcleo 1 fica com a medição de força e o eixo, que dependem de tempo, e o núcleo 0 com a comunicação e os sensores; o estado compartilhado é protegido por mutex. Calibração, posições, correntes e limiar ficam na memória não volátil. A origem não é gravada, porque o eixo pode ter sido movido com a placa desligada.

*Tabela 1 – Tarefas do firmware.*

| Tarefa | Núcleo | Período | Função |
| :--- | :---: | :--- | :--- |
| Força | 1 | 2 ms | lê o ADS1232, filtra e tara |
| Eixo | 1 | 5 ms | rampa e rotinas da Figura 3 |
| Comando | 0 | 10 ms | executa os comandos da USB |
| Botões | 0 | 10 ms | lê B1 a B4 |
| Telemetria | 0 | 200 ms | envia as duas linhas |
| Driver | 0 | 50 a 500 ms | lê o estado do TMC2209 |
| Sensores | 0 | 200 ms | lê os INA226 e o BME280 |

### 5. Teste do projeto

A bancada foi usada em ensaios reais por pessoas que não participaram do projeto. Com isso foram validadas a usabilidade do programa e os resultados, comparados aos do ensaio manual que o laboratório usava antes da bancada, com os mesmos protetores auditivos.

Os usuários anotaram os defeitos encontrados. Quase todos são de interface, como tamanho de texto, texto sobreposto e posição de elementos na tela; parte já foi corrigida e o restante segue em correção.

Os testes também mostraram dois problemas na placa:

- **Temperatura:** o BME280 é soldado na placa e, mesmo isolado por rasgos (Etapa 3), é aquecido pelo driver do motor e pelo regulador de tensão. Em média, mediu 1,7 °C acima de um termômetro externo.
- **Faíscas no conector de 24 V:** um capacitor ficou antes do eFuse, fora da partida suave (soft-start); ao ligar a fonte, ele puxa um pico de corrente que faz o conector faiscar.

### 6. Ajustes necessários

#### 6.1 Software

Além dos defeitos de interface citados na seção 5, alguns problemas só apareceram com a bancada funcionando (Tabela 2).

*Tabela 2 – Ajustes no firmware e no programa.*

| Problema | Ajuste |
| :--- | :--- |
| Linha corrompida continuava JSON válido | soma de verificação |
| Linha única de telemetria se perdia | duas linhas, de 5 Hz e 1 Hz |
| Motor parado e energizado alterava a força | motor desligado ao parar |
| Tara zerava a força do protetor apoiado | tara com o protetor afastado |
| Micropasso perdido dobrava o deslocamento | leitura de volta e trava no programa |
| Detecção de batente disparava na partida | armada após o ajuste do driver |

#### 6.2 Placa

As correções já estão em desenvolvimento. O sensor de temperatura passará para um módulo com conector, fora do case, para medir a temperatura real do ambiente. O capacitor será movido para depois do eFuse, dentro da partida suave.

#### 6.3 Estrutura

Não foi encontrado outro ajuste além do suporte do pino de apoio, reprovado na Etapa 3, cuja nova versão está em produção.

## Referências

As referências citadas estão em [`Referencias.md`](Referencias.md).
