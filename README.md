# Bancada automatizada para determinação de força do arco de protetores auditivos tipo concha

**Bancada automatiza o ensaio de força do arco de protetores auditivos, definido pela norma BS EN 13819-1. A concha do protetor é apoiada sobre um prato montado em uma célula de carga, e um motor de passo faz o deslocamento da concha do prato. A leitura da força é registrada automaticamente 120 segundos após a liberação, enquanto um sensor acompanha a temperatura e a umidade exigidas pela norma. O ensaio é operado pelo computador ou pelos comandos da própria bancada.

Essa força é o que mantém as conchas pressionadas contra a cabeça: se for baixa demais, a vedação falha e o protetor deixa de atenuar o ruído; se for alta demais, o usuário sente desconforto e tende a retirar o equipamento antes do fim da jornada. Medi-la é, portanto, parte da verificação de que o protetor realmente cumpre a função de proteger a audição do trabalhador.**

O desenvolvimento foi dividido em quatro etapas:

- [Etapa 1](./etapa_1/README.md) (10/09/2026): Esboço da estrutura, diagrama de hardware de comunicação, descrição da norma e especificação dos componentes.
- [Etapa 2](./etapa_2/README.md) (01/10/2026): Definição dos componentes, diagrama do firmware e software, estrutura 3d externa e esquemáticos do circuito.
- [Etapa 3](./etapa_3/README.md) (29/10/2026): Diagramas de bloco completos, testes dos componentes e projeto da PCI.
- [Etapa 4](./etapa_4/README.md) (10/12/2026): Implementação do software e firmware, finalização e testes do projeto e aplicação de ajustes.

## Requisitos

Este projeto foi implementado com os seguintes módulos, softwares e hardwares:

- **Placa de controle própria** (PCI de duas camadas, Etapa 3), com o ESP32-S3-WROOM-1-N8, o conversor ADS1232 para a célula de carga, o driver de motor TMC2209, dois monitores de energia INA226, o sensor ambiental BME280, LED WS2812D e quatro botões.
- **Mecânica:** célula de carga, motor de passo NEMA 17 com fuso T8 de 2 mm por volta e estrutura em alumínio sobre mesa linear.
- **Alimentação:** fonte externa de 24 V para o motor e USB-C para a lógica e a comunicação.
- **Firmware:** C++ sobre o ESP-IDF 5.4 (FreeRTOS), compilado com o PlatformIO.
- **Programa do computador:** C# sobre o .NET 10, com interface em Avalonia 11.2, para Windows.

## Visão geral

<p align="center">
  <img src="etapa_4/assets/comunicacoes.svg" alt="Diagrama de blocos da bancada" width="900"><br>
  <em>Figura 1 – Diagrama de blocos da bancada.</em>
</p>

A Figura 1 mostra os blocos da bancada e como eles se ligam.

- **Computador:** conduz o ensaio pelas etapas definidas na norma, mostra força, posição, temperatura e umidade em tempo real e grava os resultados em CSV. Conversa com a placa por mensagens JSON pela USB.
- **ESP32-S3:** executa o firmware, dividido em sete tarefas nos dois núcleos. Lê os sensores, gera os passos do motor, executa as rotinas do eixo e responde aos comandos do computador.
- **Medição de força:** a célula de carga sob o prato gera um sinal de milivolts, convertido pelo ADS1232 com 24 bits a 10 amostras por segundo.
- **Movimento:** o TMC2209 aciona o motor NEMA 17, que move pelo fuso o anteparo de deslocamento, que afasta a concha do prato e a devolve. A origem do eixo é encontrada sem chave de fim de curso, pela detecção de travamento do próprio driver.
- **Monitoramento:** dois INA226 medem tensão e corrente dos barramentos de 24 V e de 5 V, e o BME280 mede a temperatura e a umidade do ambiente do ensaio.
- **Interface na bancada:** LED de estado, quatro botões e conector para o display.

## Protótipo

<p align="center">
  <img src="etapa_3/assets/Imagens_e_diagrama/estrutura_protetor_frente.jpg" alt="Estrutura da bancada com um protetor montado" width="500"><br>
  <em>Figura 2 – Estrutura da bancada com um protetor tipo concha montado.</em>
</p>

A Figura 2 mostra a estrutura montada com um protetor tipo concha. As conchas ficam apoiadas nos pratos laterais, e um deles está montado sobre a célula de carga, que mede a força do arco. No centro, o motor de passo move pelo fuso o anteparo de deslocamento, que afasta a concha do prato e a devolve a cada medição; a força é lida 120 s depois dessa liberação. A base é uma mesa linear com volante, usada para ajustar a distância entre os pratos ao tamanho do protetor. A placa de controle fica em um case de alumínio e se liga ao computador pela USB.
