# Protocolo de Comunicação — Placa ↔ Software

**Transporte:** USB CDC (serial nativa do ESP32-S3)
**Formato:** JSON, uma mensagem por linha, terminada em `\n`
**Codificação:** UTF-8, sem acentos nas chaves

Uma mensagem por linha permite que ambos os lados usem leitura por linha (até o `\n` no firmware, `ReadLine()` no C#) sem precisar de máquina de estados de parsing.

---

## 1. Telemetria (Placa → PC)

Duas linhas, em duas cadências: a **rápida** (`tp` 1) a 5 Hz e a **lenta**
(`tp` 2) a 1 Hz. Exemplo, com os valores encurtados:

```json
{"tp":1,"t":123456,"forca":4.901,"massa":499.8,"sat":0,"pos":16000,"dest":16000,"mov":0,"sps":0,"mot":0,"refok":1,"susp":0,"poson":1,"mstepok":1,"rot":0,"tarando":0,"tarapct":0,"sg":0,"sgok":0,"tstep":0,"diag":0,"ck":"1A2B"}
{"tp":2,"t":123456,"pul":0,"cal":1,"desc":3,"peso":1234.5,"bruto":62841,"conv":18402,"v24":24.051,"p24":20.49,"i24ma":852.31,"i24mx":901.2,"v5":5.021,"p5":0.61,"i5ma":121.47,"i5mx":130.0,"temp":24.3,"umid":55.2,"pres":1013.2,"tmc":1,"terr":0,"mstep":16,"ma":400,"corref":300,"sgt":25,"sglv":80,"sgerr":0,"rfez":0,"rtot":0,"btn":0,"bc":[12,3,0,7],"inv":0,"pson":1,"piso":0,"tton":1,"teto":40000,"afast":16000,"medic":40000,"ck":"3C4D"}
```

| Chave | Tipo | Unidade | Descrição |
| :--- | :--- | :--- | :--- |
| `pul` | inteiro | — | Pacotes que a placa deixou de montar por não ler o estado a tempo |
| `t` | inteiro | ms | Tempo da placa desde a partida |
| `massa` | float | g | Massa, após tara e calibração |
| `forca` | float | N | Força derivada da massa |
| `cal` | inteiro | — | Calibração válida gravada (0 ou 1) |
| `peso` | float | contagens | Leitura filtrada do ADS1232, após tara |
| `bruto` | float | contagens | Leitura sem filtro nem tara, para diagnóstico |
| `conv` | inteiro | — | Conversões acumuladas desde o boot |
| `sat` | inteiro | — | Conversor saturado (0 ou 1) |
| `v24` | float | V | Tensão do barramento de 24V |
| `i24ma` | float | **mA** | Corrente do barramento de 24V |
| `p24` | float | W | Potência do barramento de 24V |
| `v5` | float | V | Tensão do barramento de 5V |
| `i5ma` | float | **mA** | Corrente do barramento de 5V |
| `p5` | float | W | Potência do barramento de 5V |

> As correntes trazem a unidade no nome da chave porque ela já se perdeu uma
> vez. Antes eram `i24` e `i5`, em ampères, e a tela escrevia "mA" sem
> converter: 14 mA reais apareciam como `0 mA`, e a leitura parecia um sensor
> morto. A potência é que denunciou — ela é V × I, então não podia ser 0,35 W
> com corrente nula. Firmware e programa precisam subir juntos: com nomes
> diferentes um não casa com o outro, em vez de mostrar um número mil vezes
> errado em silêncio.
>
> As duas casas decimais acompanham o que o chip realmente resolve: o shunt de
> 24 V (20 mΩ) dá 0,125 mA por bit e o de 5 V (110 mΩ) dá 0,023 mA.
| `temp` | float | °C | Temperatura (BME280) |
| `umid` | float | % | Umidade relativa (BME280) |
| `pres` | float | hPa | Pressão atmosférica (BME280) |
| `tmc` | inteiro | — | Driver respondendo pela UART (0 ou 1) |
| `terr` | inteiro | — | Falhas: bit 0 temperatura, 1 curto. Bobina aberta não é lida (ver nota abaixo) |
| `mstep` | inteiro | — | Divisão de microstep **lida de volta** do chip |
| `mstepok` | inteiro | — | A divisão lida é a que a bancada exige (0 ou 1) |
| `tarando` | inteiro | — | Há uma tara em andamento (0 ou 1) |
| `tarapct` | inteiro | % | Andamento da tara, de 0 a 100 |
| `tp` | inteiro | — | **1 = linha rápida (5 Hz), 2 = linha lenta (1 Hz)** |
| `i24mx` | float | mA | Pico de corrente da janela, 24 V |
| `i5mx` | float | mA | Pico de corrente da janela, 5 V |

> **Saíram `v24mn`, `v24mx`, `v5mn` e `v5mx`**, a faixa de tensão do último
> segundo. Ninguém usava, e a tela ganhava uma linha a mais em cada barramento
> por nada. O pico de corrente ficou.
>
> **O bit 2 de `terr`, bobina aberta, deixou de ser lido.** A detecção do
> TMC2209 só vale girando sob corrente plena e acusa falso em StealthChop, que
> é obrigatório aqui. Na tela de bancada aparecia "acusou bobina aberta" quase
> o tempo todo com o motor funcionando normalmente.

> **A telemetria vai em duas linhas, com cadências diferentes.** A perda do
> enlace é por pacote USB, não por linha — medido, 0,72 % de cada pacote de 64
> bytes. Uma linha de 646 bytes atravessa onze pacotes e perde 7 % das vezes;
> uma de 243 atravessa quatro e perde 2,6 %.
>
> O critério da divisão não é importância, é o que se perde entre duas
> leituras. Na **rápida** vai o que o PC usa para decidir — força, posição,
> `mov`, e as travas `refok`/`susp`/`poson`/`mstepok` — mais o que descreve
> evento curto demais para 1 Hz: StallGuard durante a busca, e a tara. Na
> **lenta**, tudo que muda devagar.
>
> Os barramentos ganharam mínimo e máximo da janela, e é isso que faz 1 Hz ser
> melhor do que os 5 Hz anteriores: afundamento sob carga dura milissegundos e
> nunca apareceu numa amostra isolada. Os botões também não perdem nada, porque
> a placa manda o contador de apertos.
>
> Cada campo pertence a **exatamente uma** das duas linhas. É o que impede o
> erro novo que a divisão torna possível: o campo que ninguém alimenta e fica
> parado no valor inicial, sem erro de compilação nem exceção.
| `ck` | texto | — | **Soma de verificação**, quatro dígitos hexadecimais |

> **Toda linha fecha com `ck`**, inclusive os acks. É a soma de 16 bits de
> todos os bytes da linha *sem* o campo `ck`, fechada em `}`. Quem recebe
> remonta esse texto, soma e compara; não batendo, descarta.
>
> Existe porque uma linha mutilada continuava sendo JSON válido. A USB CDC
> perdia um trecho do meio quando o buffer de saída enchia, e o que sobrava
> remendava com o final: `"pos":16` emendou com `0,"inv":0` e virou `"pos":0`
> — o eixo parado reportando posição zero, sem erro e sem alarme.
>
> Linha sem `ck` é aceita, para firmware antigo continuar conversando.

> **A tara virou assíncrona.** `tare` responde `{"ack":"tare","ok":true,"est":
> "iniciada"}` na hora e o trabalho acontece depois, dentro da task de força,
> ao longo de uns 5,5 s. O resultado chega num **segundo** ack, com `zero`,
> `usad` e `rejei` — quantas amostras entraram na média e quantas saíram por
> destoarem.
>
> O comando aceita `amostras` (padrão 50, teto 64). A 10 SPS, 50 amostras são
> 5 s de promediação.
>
> Duas razões para ter saído da task de comando. A primeira é que a task de
> força é a dona do ADC: com as duas lendo, cada uma ficava com parte das
> conversões. A segunda é que **a placa desliga o motor antes de tarar** —
> energizado ele perturba a leitura da célula. `tare` e `cal` recusam com o
> eixo em movimento, e também com uma rotina em andamento (`"rotina em
> andamento"`): na pausa entre duas pernas o eixo está parado, mas soltar o
> motor ali faria a perna seguinte ser recusada com o motor solto.

> `mstep` não é o que o firmware pediu, é o que o chip confirmou. A diferença é
> a razão de o campo existir: o TMC2209 descarta em silêncio o quadro cujo CRC
> não confere, então uma escrita perdida deixa o chip numa divisão e o firmware
> acreditando em outra. Com MS1 e MS2 aterrados ele nasce em 1/8; esta bancada
> precisa de 1/16. Perdida aquela escrita, cada passo anda o dobro e **toda
> distância em milímetro sai com o dobro do valor**, sem erro e sem alarme.
>
> Por isso `mstepok` em 0 invalida o ensaio: não é um aviso de driver, é a
> escala do eixo. O comando `tmcping` reescreve a configuração e lê de volta,
> e devolve `mstep`, `mstepok` e `tent` (tentativas gastas).
| `ma` | inteiro | mA | Corrente de regime aplicada ao driver |
| `sg` | inteiro | — | Carga do StallGuard (0 a 510); cai com o esforço |
| `sgt` | inteiro | — | Limiar; o disparo ocorre abaixo do dobro dele |
| `sglv` | inteiro | — | Carga com o eixo livre, medida no último armamento |
| `tstep` | inteiro | — | Período entre passos medido pelo chip |
| `diag` | inteiro | — | Nível do pino de diagnóstico (0 ou 1) |
| `rot` | inteiro | — | Estado da rotina: 0 parada, 1–3 referenciando, 4–7 ciclando |
| `rfez` | inteiro | — | Ciclos concluídos |
| `rtot` | inteiro | — | Ciclos pedidos; zero é sem fim |
| `btn` | inteiro | — | Bitmask do estado dos botões (bit 0 = B1) |
| `bc` | vetor | — | Acionamentos acumulados de B1 a B4 |
| `mot` | inteiro | — | Motor energizado (0 ou 1). Em repouso é 0: a placa solta o motor 300 ms depois de parar |
| `sps` | inteiro | passos/s | Velocidade instantânea |
| `pos` | inteiro | passos | Posição desde o zero definido pelo operador |
| `dest` | inteiro | passos | Destino do movimento em curso |
| `mov` | inteiro | — | Eixo em movimento (0 ou 1) |
| `susp` | inteiro | — | Referência perdida desde o último zero (0 ou 1) |
| `inv` | inteiro | — | Sentido de avanço trocado (0 ou 1) |
| `pson` | inteiro | — | Limite inferior ativo (0 ou 1) |
| `piso` | inteiro | passos | Posição mínima admitida |
| `tton` | inteiro | — | Limite superior ativo (0 ou 1) |
| `teto` | inteiro | passos | Posição máxima admitida |
| `afast` | inteiro | passos | Posição afastada, onde o anteparo de deslocamento fica longe do prato |
| `medic` | inteiro | passos | Posição de medição, onde o protetor é solto no prato |
| `poson` | inteiro | — | As duas posições estão gravadas (0 ou 1) |
| `corref` | inteiro | mA | Corrente usada no referenciamento |
| `refok` | inteiro | — | A origem corresponde a um ponto real do mecanismo (0 ou 1) |

> **Saíram `giro`, `trunc` e `dir`.** `giro` dizia se o eixo girava sem
> destino, o que só acontecia com o comando `motor`, que também saiu. `trunc`
> contava linhas que não couberam na USB, do tempo da caça à perda de linhas —
> a soma de verificação já faz o PC descartar a linha mutilada, e o painel de
> comunicação que mostrava o número saiu antes. `dir` constava desta tabela mas
> nunca foi enviado.

O campo `t` usa o relógio da placa, não o do PC. O programa não o lê; fica para
quem captura a serial com um monitor. O buffer do USB agrupa mensagens, então o horário de chegada no PC não corresponde ao momento da amostragem.

### A referência e as duas posições

`pos` conta passos a partir da origem, que fica no batente da carcaça do motor.
É a **única** referência de posição desta bancada: o motor gira sempre para o
mesmo lado, a castanha vai contra o corpo do motor, e aquele ponto é o zero.

Dali o ensaio acontece entre duas posições fixas, gravadas na placa em `afast` e
`medic`. A de medição é também o **limite de curso**: além dela o eixo não tem o
que fazer, e passar dali seria ir contra a célula.

A célula de carga **não participa de posicionamento**. Houve aqui uma rotina que
procurava o prato encostando nele e lendo a força; foi removida, porque o
anteparo de deslocamento não pressiona o protetor contra o prato — apenas o
libera sobre ele.

`refok` existe porque o PC não tem como concluir isso sozinho. Ao ligar, a placa
conta zero passos a partir de onde o eixo estiver, e esse zero não corresponde a
lugar nenhum. A confirmação de um comando chega quando ele é aceito, não quando
termina, e a rotina volta ao estado parado tanto ao concluir como ao desistir.

## 2. Comandos (PC → Placa)

### 2.1. Controle do LED

```json
{"cmd":"led","r":255,"g":128,"b":0}
```

Componentes de 0 a 255.

O software envia este comando continuamente enquanto as barras de cor são
arrastadas, agrupando os envios em intervalos de 50 ms. Sem esse agrupamento, um
único arrasto geraria centenas de mensagens por segundo.

### 2.2. Rampa e sentido

Não há comando de giro livre. Todo movimento tem destino — `mover`, ou as
rotinas `referenciar` e `ciclar` —, e o comando `motor`, que girava até um
`parar`, saiu: o PC nunca o mandava, e era o único jeito de pôr o eixo andando
sem ponto de chegada.

A troca de sentido interrompe os pulsos antes de alterar o pino DIR e os
restabelece depois. O TMC2209 exige nível estável em DIR nas proximidades das
bordas de STEP; alterar o sentido com o trem de pulsos ativo faz o driver perder a
referência de posição do microstep.

A velocidade é alcançada por rampa. Um motor de passo comandado diretamente de
zero a uma velocidade alta não consegue acelerar o rotor no tempo de um passo:
perde sincronismo e vibra no lugar em vez de girar.

### 2.3. Desligar o Motor

```json
{"cmd":"off"}
```

Corta o movimento e desenergiza as bobinas. É a parada de segurança: depois
dela o motor não consome nem aquece, o que dispensa desconectar a fonte entre
um ensaio e outro.

Com o eixo **parado** não custa a referência: o fuso T8 é autotravante e o
mecanismo não se move sozinho. Com o eixo **em movimento**, custa — o rotor
segue por inércia contra o campo e escorrega passos sem conta —, e a placa
passa a reportar `susp` em 1.

> **O motor só fica energizado em movimento.** Parado, a placa o solta sozinha
> 300 ms depois do último passo, sem comando nenhum, e o próximo comando de
> movimento energiza de novo antes do primeiro passo. Energizado, ele perturba
> a leitura da célula mesmo sem girar — a força no visor andava sem nada ter
> acontecido na bancada.
>
> A decisão de soltar roda na task de comando, entre um comando e outro, e não
> na task do eixo. Um movimento energiza e em seguida manda andar; se outra
> task pudesse soltar o motor entre as duas coisas, o movimento seria recusado
> com `"eixo solto"`.
>
> Não há exceção. Existia `hold`, que mantinha o motor energizado parado com
> retenção plena, e ele saiu: o fuso autotravante segura o mecanismo sozinho,
> e um motor energizado parado é justamente o que faz a força no visor andar.
> A placa responde `hold` como comando desconhecido.
>
> Dentro de uma rotina vale o mesmo: na pausa de cada extremo do `ciclar`, o
> motor sai do circuito 300 ms depois de parar e volta antes da perna
> seguinte.

### 2.4. Posicionamento

A placa conta os passos que de fato emite, e a posição resultante é exata por
construção — ela reflete o que saiu pelo pino, não o que se pretendia mandar.

A origem é o batente do corpo do motor, achado pelo referenciamento (2.5). O
zero manual existe para quando ele não puder rodar. A referência não sobrevive
à reinicialização, porque o eixo pode ter sido movido com a placa desligada, e
uma referência errada é pior que referência nenhuma.

#### Definir o zero

```json
{"cmd":"zero"}
```

Adota a posição atual como zero. **Não movimenta o eixo**: apenas zera a
contagem onde ele estiver. Recusado se o eixo estiver em movimento.

Os limites de curso acompanham o deslocamento da origem, para continuarem
marcando os mesmos pontos físicos.

#### Mover

```json
{"cmd":"mover","passos":-400,"sps":800}
{"cmd":"mover","para":0,"sps":800}
```

| Campo | Descrição |
| :--- | :--- |
| `passos` | Deslocamento relativo; o sinal indica o sentido |
| `para` | Destino absoluto, na referência do zero definido |
| `sps` | Velocidade de regime em passos por segundo |

`passos` e `para` são alternativos; quando `para` está presente, ele prevalece.
O eixo é energizado automaticamente — pedir deslocamento implica querer isso.

Recusado se o eixo já estiver em movimento, se `sps` exceder o teto, ou se o
destino cair fora dos limites de curso. A recusa vem com o motivo em `err`.

A velocidade é alcançada por rampa, e a frenagem começa sozinha a tempo de
parar no ponto pedido.

#### Parar

```json
{"cmd":"parar","agora":false}
```

Com `agora` falso, o eixo desacelera e para onde a rampa terminar. Os passos da
frenagem são contados como quaisquer outros, então a posição continua válida.

Com `agora` verdadeiro, os pulsos são cortados na hora. O rotor pode escorregar
sem que nada seja contado, e a placa passa a reportar `susp` em 1.

#### Sentido de avanço

```json
{"cmd":"sentido","inv":true}
```

Troca o lado para o qual o deslocamento positivo gira. Qual lado é qual depende
de como as bobinas chegam ao driver, o que nenhum software descobre sozinho.

Gravado na memória não volátil: sobrevive a desligar e a regravar o firmware,
porque é propriedade do mecanismo e não do programa.

#### Limites de curso

Não têm comando próprio. O inferior fica em zero, a origem; o superior **é** a
posição de medição, e nasce e morre com as posições de trabalho (2.5.1).
Derivar o teto delas, em vez de marcá-lo à parte, elimina a chance de os dois
números discordarem.

Havia um comando `limites`, que gravava piso e teto quaisquer. O PC nunca o
mandava, e ele permitia justamente o desacordo acima — um teto além da posição
de medição, contra a célula. Saiu. A placa responde `limites` e `motor` como
comandos desconhecidos.

### 2.5. Referenciamento no Batente

```json
{"cmd":"referenciar","sentido":-1,"sps":600,"recuo":400}
```

| Campo | Descrição |
| :--- | :--- |
| `sentido` | Lado em que fica o batente: 1 ou −1 |
| `sps` | Velocidade da busca |
| `recuo` | Passos a afastar do batente antes de marcar o zero |

Move o eixo contra o batente rígido do lado do motor até o driver detectar o
travamento, afasta e adota o ponto afastado como zero.

O PC manda sempre os três campos, com `sentido` −1 — o lado do motor, de onde as
posições crescem em direção ao prato. Zero em `sps` ou `recuo` faz a placa usar
o padrão dela (600 passos/s, 400 passos), nunca "não afastar"; sem `sentido`, ela
assume −1.

> **Até a rodada 7 o ensaio mandava `sentido` +1.** O referenciamento que o
> ensaio dispara sozinho, quando começa sem origem, tinha o sentido escrito à
> parte do botão de Ajustes, e fixo no lado do prato. O botão procurava no lado
> certo. Agora os dois passam pelo mesmo método no PC.

Durante a busca a placa reduz a corrente para 300 mA e **suspende os limites de
curso**, porque o movimento vai justamente para fora da faixa conhecida. Ambos
voltam ao final, com ou sem sucesso. O limite superior, porém, não volta: ele
guardava uma distância contada da origem anterior, que deixou de existir.

A detecção só é armada depois de 400 ms de movimento. Durante a rampa a
velocidade é baixa, a força contraeletromotriz é fraca, e a leitura de carga
cai sozinha — o chip não distingue isso de um batente. No mesmo instante, o
`TCOOLTHRS` é calculado a partir do `TSTEP` que o chip mede em regime.

Não encontrando o batente em 30 s, desiste e informa o motivo.

#### Ajuste do limiar

```json
{"cmd":"sg","thrs":60}
```

O chip compara a carga com o **dobro** do limiar. Para disparar quando a carga
cair a 120, o limiar é 60.

**O ponto de disparo precisa cair entre a carga travada e a carga livre.**
Abaixo da travada nunca dispara; acima da livre dispara com o eixo girando
solto. A carga livre vai na telemetria em `sglv`, medida pela própria placa no
instante em que arma a detecção, e o referenciamento é **recusado** quando o
disparo fica acima dela — em vez de marcar uma origem em lugar arbitrário.

Medido nesta bancada em 300 mA, 600 passos/s e 1/16: carga livre 80, limiar 25,
disparo em 50, travamento detectado em 48.

### 2.5.1. Posições de Trabalho

```json
{"cmd":"pos","afastada":10.0,"medicao":25.0}
```

Em **milímetros** contados da origem. A placa converte pela escala do mecanismo,
que é constante de compilação nela, e grava as duas na memória não volátil. A
resposta traz `afastada` e `medicao` em passos.

Recusado se a de medição não for maior que a afastada, ou se passar do curso
mecânico do fuso. Definir as posições **liga o limite de curso** no valor da
posição de medição.

```json
{"cmd":"posclear"}
```

Esquece as duas e desliga o limite de curso junto, porque ele é derivado delas.

O comando `zero` (origem manual) também as esquece: eram contadas da origem
anterior, e com outra origem apontam para outros pontos do mecanismo. Isso não
acontece no referenciamento automático, em que a origem é sempre o mesmo batente
rígido.

### 2.5.2. Corrente de Referenciamento

```json
{"cmd":"corrref","ma":300}
```

Corrente usada durante a busca do batente, mais baixa que a de trabalho. Gravada
na placa junto das posições. Mexer nela muda a carga de repouso do StallGuard,
então o limiar medido deixa de valer e precisa ser remedido.

A confirmação traz o valor adotado em `ma`, como a da corrente de ensaio:
`{"ack":"corrref","ok":true,"ma":300}`. Até a rodada 7 ele vinha em `corrente`,
campo que o PC não lia.

## 3. Respostas (Placa → PC)

### 3.1. Confirmação de Comando

```json
{"ack":"led","ok":true}
```

Todo comando recebe confirmação. Sem isso, o software não distingue "comando executado" de "comando perdido".

### 3.2. Erro

```json
{"ack":"mover","ok":false,"err":"acima do limite superior"}
```

### 3.2.1. Fim de Rotina

```json
{"ack":"rotina","ok":false,"err":"limiar alto demais: o disparo ficaria acima da carga de repouso, e o eixo contaria como travado desde a partida"}
{"ack":"rotina","ok":true,"res":"batente encontrado e origem marcada"}
```

Sem pedido do PC: a placa manda quando um `referenciar` ou um `ciclar` acaba,
por qualquer motivo. `ok` diz se a rotina chegou ao que se propunha — origem
marcada, ciclagem completa —; cancelar conta como `false`. O texto vai em `err`
na falha, como em qualquer recusa, e em `res` no sucesso.

> **Por que existe.** A confirmação de `referenciar` sai quando a rotina é
> ACEITA. O fim só se via pela telemetria, que diz que a rotina parou mas não
> por quê, e o PC esperava 45 s para anunciar "não achou o fim de curso" mesmo
> quando a placa tinha desistido no primeiro segundo por outro motivo.

### 3.3. Resposta ao Ping

```json
{"ack":"ping","ok":true,"fw":"0.2.0-idf","hw":"1.0.0","cal":1,"escala":420.7,"zero":61280,"passosmm":1600,"cursomm":50,"mstep":16,"txbuf":2048,"heap":210000,"heapmin":180000}
```

`passosmm`, `cursomm` e `mstep` são as constantes do mecanismo, de que o PC tira
todas as conversões entre passo e milímetro. `txbuf`, `heap` e `heapmin` — o
buffer de saída da USB medido e a memória livre, agora e no pior momento — o PC
não lê: ficam para quem conversa com a placa por um monitor serial.

A versão do firmware na resposta ao ping é o que dá rastreabilidade aos ensaios: sem ela, um relatório antigo não permite saber com qual firmware os dados foram coletados.

---

## 4. Notas de Implementação

**Conexão automática.** Não há porta para escolher. O PC olha as portas duas vezes por segundo e abre só as da Espressif (VID 303A — a USB-Serial-JTAG do ESP32-S3); no Windows, o VID sai do registro de dispositivos USB. Porta aberta não é placa: ela só conta como conectada quando chega a primeira linha íntegra com `tp` ou `ack`. Uma candidata que não se apresenta em 3 s fica de lado por 5 s. Abrir qualquer porta para perguntar seria arriscado — abrir a porta de muitas placas de desenvolvimento as reinicia.

**Reconexão.** A porta USB CDC desaparece quando a placa reinicia, porque quem cria o dispositivo USB é o próprio chip. A leitura cai, a porta é fechada e a busca recomeça sozinha. Uma placa travada continua com a porta aberta e muda: 4 s sem linha íntegra contam como placa perdida.

**Gravar firmware com o programa aberto.** A busca automática tomaria a porta de volta no meio da gravação — o gravador reinicia o chip, e a porta que some e reaparece parece uma placa recém-ligada. Por isso a tela de bancada tem "Liberar a porta", que solta a USB e para a busca até "Voltar a conectar".

**Baudrate.** É ignorado no USB CDC — a taxa real é a do barramento USB. O valor configurado (115200) existe apenas por compatibilidade de API.

**Extensibilidade.** Adicionar uma chave nova à telemetria não quebra o software: o desserializador ignora campos desconhecidos. Remover ou renomear uma chave, sim.

**Evolução futura.** Se for necessário garantir integridade (ruído na linha, cabos longos), o padrão do time usa CRC anexado à mensagem. Para comunicação USB curta, o próprio protocolo USB já faz verificação de erro em hardware.
