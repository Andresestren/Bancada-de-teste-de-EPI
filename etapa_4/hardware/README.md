# Hardware

A placa da bancada é uma PCI de duas camadas, de 100 × 70 mm, projetada no KiCad e fabricada na Etapa 3. Ela recebe duas alimentações: 24 V de uma fonte externa, usados só pelo driver do motor, e 5 V da porta USB-C, que alimentam o restante do circuito. Cada entrada passa por um eFuse, que limita a corrente e corta a alimentação fora da faixa, e os 3,3 V da lógica saem de um regulador linear. Os esquemáticos estão na [Etapa 2](../../etapa_2/README.md) e o layout e os testes da placa na [Etapa 3](../../etapa_3/README.md).

| Bloco | Componente | Função | Ligação com o ESP32-S3 |
| :--- | :--- | :--- | :--- |
| Microcontrolador | ESP32-S3-WROOM-1-N8 | controla a placa e conversa com o computador | — |
| Conversor da célula de carga | ADS1232 | converte o sinal da ponte da célula, 24 bits a 10 amostras/s | serial de dois fios |
| Driver do motor | TMC2209 | aciona o motor NEMA 17 com micropasso e detecta o batente | UART de fio único e STEP/DIR/EN/DIAG |
| Monitor do barramento de 24 V | INA226 (0x40) | tensão, corrente e potência do driver | I2C |
| Monitor do barramento de 5 V | INA226 (0x45) | tensão, corrente e potência da lógica | I2C |
| Sensor ambiental | BME280 (0x76) | temperatura e umidade do ensaio | I2C |
| LED de estado | WS2812D | sinalização por cor | um fio (RMT) |
| Botões | B1 a B4, com filtro RC | comandos na própria bancada | entradas digitais |
| Display | conector I2C (0x3C) | reservado para as telas da bancada | I2C |
| Proteção da entrada de 24 V | TPS26630 | eFuse de 18 V a 28 V, limite de 2,5 A | — |
| Proteção da entrada de 5 V | TPS25210 | eFuse da entrada USB-C | — |
| Regulador de 3,3 V | TPS7A91 | alimentação da lógica | — |
| Proteção da USB | USBLC6-2SC6 | proteção contra descarga eletrostática em D+ e D− | — |

## Ligações com o ESP32-S3

| Ligação | Interface | Pinos do ESP32-S3 | Frequência de uso |
| :--- | :--- | :--- | :--- |
| Computador | USB nativa (controlador USB Serial/JTAG) | D+ e D−, com proteção USBLC6-2SC6 | telemetria a 5 Hz e 1 Hz |
| INA226 de 24 V e de 5 V, BME280, conector do display | I2C a 400 kHz | GPIO47 (SDA), GPIO48 (SCL) | INA226 a cada 200 ms, BME280 a cada 5 s |
| ADS1232 | serial de dois fios, mais o pino PDWN | GPIO10 (SCLK), GPIO9 (DOUT/DRDY), GPIO11 | 10 conversões por segundo |
| TMC2209, configuração | UART de fio único, 115200 bit/s | GPIO43 (TX, via 1 kΩ), GPIO44 (RX) | a cada 50 ms com o eixo em movimento, 500 ms parado |
| TMC2209, movimento | STEP, DIR, EN e DIAG | GPIO38, GPIO37, GPIO40, GPIO39 | até 4000 pulsos por segundo |
| LED WS2812D | um fio, 800 kHz | GPIO17 (periférico RMT) | quando o computador pede |
| Botões B1 a B4 | entradas digitais com filtro RC de 1 ms | GPIO41, GPIO42, GPIO2, GPIO1 | lidos a cada 10 ms |

## Configuração do TMC2209

Gravada pela UART na partida e conferida por leitura de volta, até cinco tentativas.

| Campo | Valor | Motivo |
| :--- | :--- | :--- |
| `pdn_disable` | 1 | o driver passa a ser controlado pela UART, e não pelo pino PDN |
| `mstep_reg_select` | 1 | o micropasso passa a vir do registrador, e não dos pinos MS1 e MS2 |
| `MRES` | 1/16 de passo | 1600 pulsos por milímetro com o fuso T8 |
| `TOFF` | 5 | habilita o estágio de potência |
| `en_spreadCycle` | 0 | modo StealthChop2, silencioso e exigido pelo StallGuard4 |
| `pwm_autoscale`, `pwm_autograd` | 1 e 1 | ajuste automático da corrente no StealthChop2 |
| `IRUN`, `IHOLD` | calculados da corrente pedida | correntes de ensaio e de busca, ajustáveis na tela de ajustes |
| `SGTHRS` | ajustável na tela de ajustes | limiar de detecção do batente; dispara abaixo do dobro |
| `TCOOLTHRS` | o dobro do `TSTEP` medido | só deixa a detecção agir na velocidade de busca |

## Firmware

O firmware está em [`firmware/`](firmware), escrito em C++ sobre o ESP-IDF 5.4. A descrição do funcionamento (tarefas, rotinas do eixo e comunicação com cada componente) está no [README da Etapa 4](../README.md), e as mensagens trocadas com o computador em [`Protocolo.md`](../Protocolo.md).

### Como compilar e gravar

O jeito mais simples é pelo PlatformIO, que instala sozinho o ESP-IDF e o compilador na primeira compilação.

1. Copie a pasta `firmware` para um caminho curto, sem espaços e sem acentos (por exemplo `C:\defa\firmware`). O ESP-IDF não aceita espaços no caminho.
2. Abra a pasta no CLion ou no VS Code com a extensão do PlatformIO e espere a importação terminar. A primeira vez demora alguns minutos.
3. Ligue a placa pelo USB e feche o programa do computador, ou use o botão "Liberar a porta" na tela de bancada, porque a porta é a mesma.
4. No terminal, dentro da pasta, rode:

```
pio run -t upload --upload-port COM9
```

trocando `COM9` pela porta da placa. Para compilar sem gravar, `pio run`.

Também é possível compilar direto pelo ESP-IDF, sem o PlatformIO:

```
idf.py set-target esp32s3
idf.py build
idf.py -p COM9 flash
```

Depois de gravado, a tela de bancada do programa mostra a versão `0.2.0-idf`. Não use a opção de apagar a flash inteira (`erase-flash`): ela apaga a calibração da célula e as posições do eixo, que ficam gravadas na placa.

## Referências

1. ESPRESSIF SYSTEMS. **ESP32-S3-WROOM-1 Datasheet**. Disponível em: https://www.espressif.com/sites/default/files/documentation/esp32-s3-wroom-1_wroom-1u_datasheet_en.pdf.
2. ESPRESSIF SYSTEMS. **ESP-IDF Programming Guide v5.4: ESP32-S3**. Disponível em: https://docs.espressif.com/projects/esp-idf/en/v5.4/esp32s3/.
3. TEXAS INSTRUMENTS. **ADS1232 Datasheet**. Disponível em: https://www.ti.com/lit/ds/symlink/ads1232.pdf.
4. ANALOG DEVICES (TRINAMIC). **TMC2209 Datasheet**. Disponível em: https://www.analog.com/en/products/tmc2209.html.
5. TEXAS INSTRUMENTS. **INA226 Datasheet**. Disponível em: https://www.ti.com/lit/ds/symlink/ina226.pdf.
6. BOSCH SENSORTEC. **BME280 Datasheet**. Disponível em: https://www.bosch-sensortec.com/media/boschsensortec/downloads/datasheets/bst-bme280-ds002.pdf.
7. PLATFORMIO. **ESP-IDF framework**. Disponível em: https://docs.platformio.org/en/latest/frameworks/espidf.html.
