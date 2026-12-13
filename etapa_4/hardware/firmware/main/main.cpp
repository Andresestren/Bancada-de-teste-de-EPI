/**
 * @file main.cpp
 * @brief Firmware da bancada DEFA, em ESP-IDF 5.4.
 *
 * Cria as tarefas, interpreta os comandos JSON do PC e monta a telemetria. O
 * acesso ao hardware (GPIO, I2C, UART, USB, memoria nao volatil, temporizador
 * e LED) usa os drivers do ESP-IDF, nas classes de components/drivers.
 *
 * Estrutura em tasks FreeRTOS:
 *
 *   Core 1 (temporalmente critico)
 *     - task_forca     : leitura do ADS1232 (bit-bang, secao critica)
 *     - task_eixo      : conduz a rampa de aceleracao do motor
 *
 *   Core 0 (demais)
 *     - task_botoes    : varredura dos quatro botoes de acao
 *     - task_sensores  : INA226 x2 + BME280, unica dona do barramento I2C
 *     - task_driver    : estado do TMC2209 pela UART
 *     - task_comando   : recebe e interpreta comandos JSON do PC
 *     - task_telemetria: envia a telemetria, a 5 Hz e a 1 Hz
 *
 * Os pulsos de STEP nascem numa interrupcao de temporizador, dentro da classe
 * Eixo. O periferico LEDC, usado antes, produz uma frequencia mas nao sabe
 * quantos pulsos emitiu — com ele existe velocidade, nao posicao. Como a
 * bancada precisa referenciar a concha e voltar a pontos conhecidos, a contagem
 * de passos passou a ser requisito, e a task_eixo cuida apenas da rampa, que
 * muda na escala de milissegundos.
 */

#include <cmath>
#include <cstdio>
#include <cstring>
#include <string>

#include <ArduinoJson.h>

#include "esp_heap_caps.h"
#include "esp_log.h"
#include "nvs_flash.h"
#include "driver/uart.h"

#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "freertos/semphr.h"

#include "pins.h"
#include "ads1232.hpp"
#include "medidor_forca.hpp"
#include "tmc_driver.hpp"
#include "ina226.hpp"
#include "eixo.hpp"
#include "rotinas.hpp"

#include "ambiente_bme280.hpp"
#include "barramento_i2c.hpp"
#include "io.hpp"
#include "led_ws2812.hpp"
#include "memoria_nvs.hpp"
#include "porta_usb.hpp"
#include "tempo.hpp"

static const char *TAG = "defa";

/*
 * A escala do eixo vive em dois arquivos e os dois precisam concordar.
 *
 * Eixo::MICROSTEP entra na conta de passos por milimetro; TMCDriver::
 * MICROSTEP_ALVO e o que o chip recebe e confirma. Se um mudar sem o outro, a
 * bancada passa a medir distancia numa escala que nao existe, e nada em tempo
 * de execucao acusa. Esta linha transforma esse descompasso em erro de
 * compilacao, que e onde ele custa minutos em vez de um dia de ensaio.
 */
static_assert((uint8_t)Eixo::MICROSTEP == TMCDriver::MICROSTEP_ALVO,
              "Eixo::MICROSTEP e TMCDriver::MICROSTEP_ALVO precisam bater: "
              "deles sai a escala de passos por milimetro");

// ---------------------------------------------------------------------------
// Instancias de hardware
// ---------------------------------------------------------------------------

static ADS1232          adc_celula(PIN_ADS_DOUT, PIN_ADS_SCLK, PIN_ADS_PWDN);
static MedidorForca     medidor(adc_celula);
static INA226           ina24(ADDR_INA226_24V, SHUNT_24V);
static INA226           ina5(ADDR_INA226_5V,  SHUNT_5V);
static AmbienteBme280   bme;
// Ordem de bytes RGB. A familia WS2812 tem variantes com ordem GRB; quando a
// ordem esta errada, os canais aparecem trocados entre si na saida.
static LedWs2812         led(PIN_LED_DIN);

// A UART0 fica livre para o driver: o console do sistema sai pela USB nativa
// do ESP32-S3 (sdkconfig), entao nada mais escreve nesta UART.
static TMCDriver         tmc(UART_NUM_0, PIN_UART_RX, PIN_UART_TX, PIN_MOT_DIAG);

static Eixo              eixo(PIN_MOT_STEP, PIN_MOT_DIR, PIN_MOT_EN);
static Rotinas           rotinas(eixo, tmc);

/**
 * @brief Pacotes de telemetria que nao chegaram a ser montados.
 *
 * Cresce quando a task nao consegue o mutex do estado a tempo. Em operacao
 * normal fica parado; subindo, indica disputa pelo mutex e vale rever quem o
 * toma e com que frequencia.
 */
static volatile uint32_t telemetria_pulada = 0;

/// Pedido de zerar a contagem dos botoes, atendido pela propria task deles.
static volatile bool     zerar_botoes = false;

/// Ajustes do eixo que precisam sobreviver a regravacao do firmware.
static MemoriaNvs        nvs_eixo;

/**
 * @brief Pedido de gravacao dos ajustes do eixo.
 *
 * Levantado pela task do eixo quando uma rotina termina, atendido pela task do
 * driver. A separacao existe porque gravar na flash bloqueia por dezenas de
 * milissegundos, e a task do eixo roda a cada cinco conduzindo a rampa.
 */
static volatile bool     gravar_eixo_pendente = false;
static constexpr const char *NVS_EIXO = "eixo";

/**
 * @brief Uma rotina acabou e o PC ainda nao sabe como.
 *
 * Levantado pela task do eixo, atendido pela de comando, que e quem escreve na
 * serial. A task do eixo nao escreve: ela conduz a rampa a cada cinco
 * milissegundos e nao pode esperar a USB.
 */
static volatile bool     fim_rotina_pendente = false;

// ---------------------------------------------------------------------------
// Estado compartilhado entre tasks
// ---------------------------------------------------------------------------

/**
 * @brief Ultimas leituras de todos os perifericos.
 *
 * Escrito pelas tasks de aquisicao e lido pela task de telemetria. Todo acesso
 * e protegido por mutex: sem isso, a telemetria poderia capturar uma amostra
 * pela metade, com alguns campos da leitura atual e outros da anterior.
 */
struct Estado
{
  int32_t peso  = 0;

  /*
   * Corrente dos barramentos em MILIAMPERES, nao em amperes.
   *
   * A unidade esta no nome porque ja custou uma vez: o firmware guardava
   * amperes, a tela escrevia "mA" sem converter, e 0,014 A virou "0 mA" na
   * cara do operador. Corrente e a grandeza ambigua deste projeto — a do motor
   * sempre foi em mA — entao aqui a unidade e explicita e a conversao acontece
   * num lugar so, na leitura.
   *
   * A potencia continua em watts, calculada a partir dos amperes.
   */
  /// Tara em andamento, e o quanto dela ja foi feito (0 a 100).
  ///
  /// A tara passou a levar cinco segundos de proposito, para promediar de
  /// verdade em vez de fotografar um instante. Cinco segundos sem nada na tela
  /// parecem travamento, entao o andamento sobe junto.
  bool    tarando    = false;
  uint8_t tara_prog  = 0;

  float   v24   = 0.0f, i24_ma = 0.0f, p24 = 0.0f;
  float   v5    = 0.0f, i5_ma  = 0.0f, p5  = 0.0f;

  /*
   * Pico de corrente dos barramentos desde o ultimo envio.
   *
   * Um pico sob carga dura milissegundos, e a leitura instantanea uma vez por
   * segundo passaria ao lado dele. Guardando o maximo da janela, o que
   * acontece ENTRE dois envios aparece.
   *
   * Havia tambem o minimo e o maximo da tensao, e sairam: ninguem usava, e a
   * tela ficava com uma linha a mais em cada barramento por nada.
   */
  float   i24_ma_max = 0.0f;
  float   i5_ma_max  = 0.0f;
  float   temp  = 0.0f, umid = 0.0f, pres = 0.0f;
  float    massa_g    = 0.0f;   ///< Massa em gramas, apos tara e calibracao
  float    forca_n    = 0.0f;   ///< Forca em newtons, derivada da massa
  int32_t  peso_bruto = 0;
  uint32_t conversoes = 0;
  bool     saturado   = false;
  bool     calibrada  = false;
  uint32_t descartadas = 0;
  uint8_t  botoes = 0;              ///< Bitmask do estado atual (bit 0 = B1)
  uint32_t btn_cont[4] = {0,0,0,0};  ///< Acionamentos acumulados por canal

  // Motor e eixo
  bool     mot_en  = false;
  uint16_t mot_sps = 0;
  uint16_t corrente_ma = 0;      ///< Corrente de regime aplicada ao driver
  bool     tmc_ok      = false;  ///< Driver respondendo pela UART
  uint8_t  tmc_falhas  = 0;      ///< bit 0 temperatura, 1 curto

  /// Divisao de microstep LIDA DE VOLTA do chip, nao a pedida.
  ///
  /// Sobe na telemetria porque e dela que sai a escala do eixo inteiro. Se o
  /// chip ficou em 1/8 quando o firmware pediu 1/16, cada passo anda o dobro e
  /// toda distancia em milimetro sai com o dobro do valor — em silencio, se
  /// ninguem publicar este numero.
  uint16_t microstep    = 0;
  bool     microstep_ok = false;

  int32_t  pos          = 0;     ///< Passos desde o zero definido pelo operador
  int32_t  pos_dest     = 0;     ///< Destino do movimento em curso
  bool     movendo      = false;
  bool     pos_suspeita = false; ///< Referencia perdida desde o ultimo zero
  bool     invertido    = false; ///< Sentido de avanco trocado
  bool     piso_on      = false;
  int32_t  piso         = 0;
  bool     teto_on      = false;
  int32_t  teto         = 0;

  /// As duas posicoes de trabalho, em passos contados da origem.
  ///
  /// Afastada e onde o anteparo de deslocamento fica longe do prato de
  /// medicao; medicao e onde ele devolve o protetor ao prato de carga. Medidas da estrutura,
  /// digitadas uma vez e gravadas na memoria nao volatil.
  int32_t  pos_afastada = 0;
  int32_t  pos_medicao  = 0;
  bool     pos_ok       = false; ///< As duas posicoes estao gravadas

  /// A origem da contagem corresponde a um ponto real do mecanismo.
  ///
  /// Quem sabe disto e a placa, e por isso ela informa. Ao ligar, a contagem
  /// comeca em zero onde o eixo estiver, e esse zero nao corresponde a lugar
  /// nenhum — o painel precisa saber a diferenca antes de mandar o eixo para
  /// uma posicao absoluta.
  bool     ref_ok       = false;

  // Rotinas automaticas
  uint8_t  rot_estado   = 0;     ///< Codigo do estado da sequencia em curso
  uint16_t rot_feitos   = 0;     ///< Ciclos concluidos
  uint16_t rot_total    = 0;     ///< Ciclos pedidos; zero e sem fim
  uint16_t sg           = 0;     ///< Carga medida pelo StallGuard (0 a 510)
  bool     sg_valido    = false; ///< A carga so tem sentido com o eixo girando
  uint32_t sg_erros     = 0;     ///< Quadros descartados por erro de verificacao
  uint8_t  sgthrs       = 25;    ///< Limiar de disparo, medido na bancada
  uint16_t corrente_ref = 300;   ///< Corrente do referenciamento, em mA
  uint16_t sg_livre     = 0;     ///< Carga com o eixo livre, no ultimo armamento
  uint32_t tstep        = 0;     ///< Periodo entre passos medido pelo chip
  bool     diag         = false; ///< Nivel do pino de diagnostico
};

static Estado             estado;
static SemaphoreHandle_t  mutex_estado;
static SemaphoreHandle_t  mutex_serial;

/// Teto de velocidade aceito nos comandos, imposto pela classe Eixo.
static constexpr uint16_t SPS_MAXIMO = Eixo::SPS_MAXIMO;

// ---------------------------------------------------------------------------
// Funcoes auxiliares
// ---------------------------------------------------------------------------

/// Buffer de saida da USB. Qualquer linha da telemetria cabe nele com folga.
static constexpr size_t BUFFER_SAIDA  = 2048;

/// Buffer de entrada da USB. Os comandos do PC sao curtos.
static constexpr size_t BUFFER_ENTRADA = 1024;

/**
 * @brief Escreve a linha inteira, ou nada.
 *
 * Aqui morava o defeito mais caro que este projeto teve: a escrita na USB
 * devolvia so parte da linha quando o buffer enchia, o resto sumia, e o que
 * sobrava remendava com a linha seguinte e continuava sendo JSON valido.
 * Medido na bancada, `"pos":16` emendou com `0,"inv":0` e o eixo parado em
 * 16000 passos reportou posicao ZERO.
 *
 * Com o driver do ESP-IDF a escrita e tudo ou nada: ele so aceita a linha se
 * ela couber inteira no buffer e, vencido o prazo, desiste dela inteira.
 * Linha perdida inteira e honesta; meia linha nao existe mais. A soma de
 * verificacao no fim de cada linha continua la para o que chegar errado.
 */
static bool escrever_tudo(const char *dados, size_t total, uint32_t prazo_ms)
{
  return porta_usb::escrever(dados, total, prazo_ms);
}

/**
 * @brief Soma de verificacao de 16 bits, em quatro digitos hexadecimais.
 *
 * Soma simples basta para o que se quer pegar aqui, que e byte sumido: perder
 * qualquer trecho muda a soma. Nao e criptografia e nao precisa ser — do outro
 * lado do cabo nao ha adversario, ha um buffer que estoura.
 */
static uint16_t soma_de_verificacao(const char *dados, size_t total)
{
  uint16_t soma = 0;

  for (size_t i = 0; i < total; i++) soma = (uint16_t)(soma + (uint8_t)dados[i]);

  return soma;
}

/**
 * @brief Manda uma linha JSON com soma de verificacao no fim, com exclusao
 *        mutua.
 *
 * O campo `ck` fecha a linha e cobre tudo que vem antes dele. Sem ele, o PC nao
 * tem como distinguir uma linha inteira de uma linha mutilada que por acaso
 * continua sendo JSON valido — e foi exatamente isso que aconteceu.
 *
 * Duas tasks escrevem na mesma porta (telemetria e confirmacoes de comando).
 * Sem o mutex, as linhas se intercalariam e o JSON chegaria corrompido.
 *
 * @param linha Texto a enviar, sem o terminador de linha.
 */
static void enviar_linha(const std::string &linha)
{
  // Espaco para o `,"ck":"XXXX"` que entra no lugar da chave final.
  std::string saida;
  saida.reserve(linha.length() + 16);

  if (linha.length() >= 2 && linha[linha.length() - 1] == '}')
  {
    const uint16_t soma = soma_de_verificacao(linha.c_str(), linha.length());

    char fim[20];
    snprintf(fim, sizeof(fim), ",\"ck\":\"%04X\"}", soma);

    saida.assign(linha, 0, linha.length() - 1);
    saida += fim;
  }
  else
  {
    saida = linha;
  }

  saida += '\n';

  if (xSemaphoreTake(mutex_serial, pdMS_TO_TICKS(100)) == pdTRUE)
  {
    escrever_tudo(saida.c_str(), saida.length(), 200);

    xSemaphoreGive(mutex_serial);
  }
}

/**
 * @brief Envia a confirmacao de um comando.
 *
 * @param cmd Nome do comando confirmado.
 * @param ok  Resultado da execucao.
 * @param err Mensagem de erro, quando aplicavel.
 */
static void enviar_ack(const char *cmd, bool ok, const char *err = nullptr)
{
  StaticJsonDocument<160> doc;
  doc["ack"] = cmd;
  doc["ok"]  = ok;

  if (err != nullptr)
  {
    doc["err"] = err;
  }

  std::string saida;
  serializeJson(doc, saida);
  enviar_linha(saida);
}

/**
 * @brief Mantem o espelho do eixo no estado compartilhado.
 *
 * A classe Eixo e a dona da posicao; o estado apenas guarda uma copia para a
 * telemetria. Centralizar a copia aqui evita que cada ponto que mexe no motor
 * precise lembrar de atualizar uma duzia de campos na ordem certa.
 *
 * @return Falso se o mutex do estado nao veio a tempo e nada foi copiado.
 */
static bool espelhar_eixo(void)
{
  if (xSemaphoreTake(mutex_estado, pdMS_TO_TICKS(50)) != pdTRUE) return false;

  estado.pos          = eixo.posicao();
  estado.pos_dest     = eixo.destino();
  estado.movendo      = eixo.ocupado();
  estado.pos_suspeita = eixo.referencia_suspeita();
  estado.invertido    = eixo.sentido_invertido();
  estado.piso_on      = eixo.piso_ativo();
  estado.piso         = eixo.piso();
  estado.teto_on      = eixo.teto_ativo();
  estado.teto         = eixo.teto();
  estado.mot_en       = eixo.habilitado();
  estado.mot_sps      = eixo.velocidade();
  estado.rot_estado   = rotinas.estado_codigo();
  estado.rot_feitos   = rotinas.ciclos_feitos();
  estado.rot_total    = rotinas.ciclos_total();
  estado.pos_afastada = rotinas.posicao_afastada();
  estado.pos_medicao  = rotinas.posicao_medicao();
  estado.pos_ok       = rotinas.posicoes_definidas();
  estado.ref_ok       = rotinas.origem_valida();

  xSemaphoreGive(mutex_estado);

  return true;
}

/**
 * @brief Grava os ajustes do eixo que devem sobreviver a reinicializacao.
 *
 * Grava apenas quando algo mudou de fato. A funcao e chamada ao fim de toda
 * rotina automatica, e um ensaio completo encerra sessenta ciclagens que nao
 * alteram nenhum destes valores: gravar em todas gastaria escritas de flash
 * para reescrever os mesmos numeros.
 */
static void salvar_ajustes_eixo(void)
{
  static bool    gravado     = false;
  static bool    g_inv       = false;
  static bool    g_piso_on   = false;
  static int32_t g_piso      = 0;
  static bool    g_teto_on   = false;
  static int32_t g_teto      = 0;
  static uint16_t g_corr_op  = 0;
  static uint16_t g_corr_ref = 0;
  static uint8_t  g_sgthrs   = 0;
  static bool    g_pos_on    = false;
  static int32_t g_afastada  = 0;
  static int32_t g_medicao   = 0;

  const bool    inv      = eixo.sentido_invertido();
  const bool    piso_on  = eixo.piso_ativo();
  const int32_t piso     = eixo.piso();
  const bool    teto_on  = eixo.teto_ativo();
  const int32_t teto     = eixo.teto();
  const uint16_t corr_op  = tmc.corrente();
  const uint16_t corr_ref = tmc.corrente_referencia();
  const uint8_t  sgthrs   = tmc.sgthrs();
  const bool    pos_on   = rotinas.posicoes_definidas();
  const int32_t afastada = rotinas.posicao_afastada();
  const int32_t medicao  = rotinas.posicao_medicao();

  if (gravado
      && inv == g_inv
      && piso_on == g_piso_on   && piso == g_piso
      && teto_on == g_teto_on   && teto == g_teto
      && corr_op == g_corr_op && corr_ref == g_corr_ref && sgthrs == g_sgthrs
      && pos_on == g_pos_on
      && afastada == g_afastada && medicao == g_medicao)
  {
    return;
  }

  g_inv      = inv;
  g_piso_on  = piso_on;
  g_piso     = piso;
  g_teto_on  = teto_on;
  g_teto     = teto;
  g_corr_op  = corr_op;
  g_corr_ref = corr_ref;
  g_sgthrs   = sgthrs;
  g_pos_on   = pos_on;
  g_afastada = afastada;
  g_medicao  = medicao;
  gravado    = true;

  nvs_eixo.abrir(NVS_EIXO, false);
  nvs_eixo.gravar_bool("inv",     eixo.sentido_invertido());
  nvs_eixo.gravar_bool("piso_on", eixo.piso_ativo());
  nvs_eixo.gravar_i32("piso",     eixo.piso());
  nvs_eixo.gravar_bool("teto_on", eixo.teto_ativo());
  nvs_eixo.gravar_i32("teto",     eixo.teto());

  // As posicoes de trabalho sao propriedade do mecanismo, como o sentido de
  // avanco. Sao medidas com paquimetro na bancada e nao mudam de um ensaio
  // para outro: redigita-las a cada regravacao do firmware seria trabalho
  // repetido sem motivo.
  // Os tres ajustes do motor acompanham as posicoes: tambem dependem deste
  // mecanismo e deste motor, e redigita-los a cada regravacao do firmware
  // significaria remedi-los.
  nvs_eixo.gravar_u16("corr_op",  tmc.corrente());
  nvs_eixo.gravar_u16("corr_ref", tmc.corrente_referencia());
  nvs_eixo.gravar_u8("sgthrs",    tmc.sgthrs());

  nvs_eixo.gravar_bool("pos_on",   rotinas.posicoes_definidas());
  nvs_eixo.gravar_i32("afastada",  rotinas.posicao_afastada());
  nvs_eixo.gravar_i32("medicao",   rotinas.posicao_medicao());
  nvs_eixo.fechar();
}


// ---------------------------------------------------------------------------
// Tasks
// ---------------------------------------------------------------------------

/**
 * @brief Leitura da celula de carga.
 *
 * O ADS1232 esta fixado em 10 SPS por hardware (pino SPEED aterrado), portanto
 * ha uma conversao nova a cada 100 ms. A task consulta o sinal de data ready e
 * bloqueia entre as tentativas, sem ocupar o processador.
 */
static void task_forca(void *param)
{
  (void)param;

  medidor.begin();

  // A tara gravada em memoria nao volatil e recuperada na inicializacao. Uma
  // tara automatica aqui sobrescreveria esse valor com o que estivesse apoiado
  // na bancada no momento do boot, o que destruiria a referencia.
  vTaskDelay(pdMS_TO_TICKS(1000));

  while (true)
  {
    if (medidor.atualizar())
    {
      if (xSemaphoreTake(mutex_estado, pdMS_TO_TICKS(50)) == pdTRUE)
      {
        estado.massa_g    = medidor.gramas();
        estado.forca_n    = medidor.newtons();
        estado.peso       = medidor.contagens();
        estado.peso_bruto = adc_celula.last_raw();
        estado.conversoes = adc_celula.conversions();
        estado.saturado   = adc_celula.is_saturated();
        estado.calibrada  = medidor.calibrada();
        estado.descartadas = medidor.descartadas();
        estado.tarando    = medidor.tarando();
        estado.tara_prog  = medidor.tara_progresso();
        xSemaphoreGive(mutex_estado);
      }
    }

    /*
     * O desfecho da tara sai daqui, e nao da task de comando.
     *
     * Quem agenda a tara recebe apenas "iniciada": o trabalho acontece nesta
     * task, uma conversao por vez, ao longo de cinco segundos. O ack de
     * verdade so existe quando ha resultado, e e esta task que o tem.
     */
    const MedidorForca::Tara desfecho = medidor.recolher_tara();

    if (desfecho == MedidorForca::Tara::Concluida)
    {
      StaticJsonDocument<192> resp;
      resp["ack"]   = "tare";
      resp["ok"]    = true;
      resp["zero"]  = medidor.zero();
      resp["usad"]  = medidor.tara_usadas();
      resp["rejei"] = medidor.tara_rejeitadas();

      std::string saida;
      serializeJson(resp, saida);
      enviar_linha(saida);
    }
    else if (desfecho == MedidorForca::Tara::Falhou)
    {
      enviar_ack("tare", false, "sem conversoes disponiveis");
    }

    // A 10 SPS ha uma conversao a cada 100 ms. Consultar a cada 2 ms mantem a
    // latencia desprezivel sem custo relevante de processamento.
    vTaskDelay(pdMS_TO_TICKS(2));
  }
}

/**
 * @brief Varredura dos quatro botoes de acao.
 *
 * Os botoes operam em logica ativa em nivel baixo e ja possuem filtro RC de
 * debounce por hardware (10 kOhm com 100 nF, constante de tempo de 1 ms), o que
 * dispensa filtragem por software. A varredura a cada 10 ms e suficiente para
 * capturar qualquer acionamento humano.
 *
 * Alem do estado instantaneo, a task conta as transicoes de solto para
 * pressionado. O contador e necessario porque a telemetria e enviada a 5 Hz: um
 * toque rapido pode comecar e terminar entre dois envios e nao apareceria no
 * estado instantaneo. Com o contador, nenhum acionamento passa despercebido.
 */
static void task_botoes(void *param)
{
  (void)param;

  static const uint8_t pinos[4] = { PIN_BTN_B1, PIN_BTN_B2,
                                    PIN_BTN_B3, PIN_BTN_B4 };

  bool     anterior[4]  = { false, false, false, false };
  uint32_t contagens[4] = { 0, 0, 0, 0 };

  // Valor impossivel para a mascara, o que forca a primeira escrita no estado
  // e sincroniza a interface logo na partida.
  uint8_t  mascara_ant = 0xFF;

  for (uint8_t i = 0; i < 4; i++)
  {
    // Os pull-ups sao externos (10 kOhm ao 3,3V), entao a entrada nao precisa
    // do pull-up interno do microcontrolador.
    io_config_entrada(pinos[i]);
  }

  TickType_t ultimo = xTaskGetTickCount();

  while (true)
  {
    uint8_t mascara = 0;
    bool    mudou   = false;

    if (zerar_botoes)
    {
      for (uint8_t i = 0; i < 4; i++) contagens[i] = 0;
      zerar_botoes = false;
      mudou = true;
    }

    for (uint8_t i = 0; i < 4; i++)
    {
      const bool pressionado = (!io_ler(pinos[i]));

      if (pressionado) mascara |= (1 << i);

      // Conta apenas a transicao de solto para pressionado
      if (pressionado && !anterior[i])
      {
        contagens[i]++;
        mudou = true;
      }

      anterior[i] = pressionado;
    }

    // Só encosta no estado quando ha o que escrever.
    //
    // Antes esta task tomava o mutex duas vezes a cada 10 ms, desse ou nao
    // alguem nos botoes: duzentas vezes por segundo, com prioridade acima da
    // telemetria. A telemetria perdia a disputa, estourava o tempo de espera e
    // enviava um pacote zerado. Com os botoes em repouso, agora nao ha disputa
    // nenhuma.
    if (mascara != mascara_ant || mudou)
    {
      if (xSemaphoreTake(mutex_estado, pdMS_TO_TICKS(50)) == pdTRUE)
      {
        estado.botoes = mascara;
        for (uint8_t i = 0; i < 4; i++) estado.btn_cont[i] = contagens[i];
        xSemaphoreGive(mutex_estado);

        mascara_ant = mascara;
      }
    }

    vTaskDelayUntil(&ultimo, pdMS_TO_TICKS(10));
  }
}

/**
 * @brief Acompanhamento do driver do motor.
 *
 * Configura o TMC2209 pela UART e vigia as falhas que ele relata. A deteccao
 * de batente por StallGuard foi retirada: ela so se calibra empurrando o
 * mecanismo contra o fim do curso, o que esta bancada nao comporta. O
 * referenciamento e manual, e a posicao vem da contagem de passos.
 *
 * O que sobrou aqui e o que continua valendo a pena vir pela UART: a corrente
 * de regime, que e a protecao do mecanismo enquanto o curso nao e conhecido, e
 * o estado de falha do chip.
 */
static void task_driver(void *param)
{
  (void)param;

  vTaskDelay(pdMS_TO_TICKS(200));

  const bool ok = tmc.begin();

  if (xSemaphoreTake(mutex_estado, pdMS_TO_TICKS(50)) == pdTRUE)
  {
    estado.tmc_ok       = ok;
    estado.corrente_ma  = tmc.corrente();
    estado.microstep    = tmc.microstep();
    estado.microstep_ok = tmc.microstep_ok();
    xSemaphoreGive(mutex_estado);
  }

  TickType_t ultimo  = xTaskGetTickCount();
  uint8_t    volta   = 0;
  bool       quente  = false;
  bool       curto   = false;

  while (true)
  {
    // Esta task atende o pedido de gravacao levantado pela task do eixo. Roda
    // no nucleo 0, a cada 50 ms e em prioridade baixa, onde uma escritura de
    // flash nao atrasa nada que dependa de tempo.
    if (gravar_eixo_pendente)
    {
      gravar_eixo_pendente = false;
      salvar_ajustes_eixo();
    }

    // A carga do StallGuard e lida depressa, porque e o numero que o operador
    // observa ao ajustar o limiar — com ela em cadencia de segundos nao se
    // enxerga a queda ao encostar no batente. As falhas mudam devagar e vao
    // uma vez a cada vinte voltas, para nao ocupar a UART de fio unico a toa.
    const uint16_t sg    = tmc.sg_result();
    const uint32_t tstep = tmc.tstep();
    const bool     diag  = tmc.diag();

    if (++volta >= 20)
    {
      volta = 0;
      tmc.ler_falhas(quente, curto);
    }

    if (xSemaphoreTake(mutex_estado, pdMS_TO_TICKS(50)) == pdTRUE)
    {
      estado.tmc_ok      = tmc.presente();
      estado.corrente_ma = tmc.corrente();
      estado.tmc_falhas  = (quente ? 1 : 0) | (curto ? 2 : 0);
      estado.microstep    = tmc.microstep();
      estado.microstep_ok = tmc.microstep_ok();
      estado.sg          = sg;

      // Parado, o chip nao tem o que medir: a forca contraeletromotriz so
      // existe com o rotor em movimento. O numero que sobra na saida e
      // residuo da ultima medicao, e mostra-lo como leitura valida levaria o
      // operador a ajustar o limiar por um valor que nao significa nada.
      estado.sg_valido   = eixo.ocupado();
      estado.sg_erros    = tmc.erros_leitura();
      estado.sgthrs      = tmc.sgthrs();
      estado.corrente_ref = tmc.corrente_referencia();
      estado.sg_livre    = rotinas.carga_livre();
      estado.tstep       = tstep;
      estado.diag        = diag;
      xSemaphoreGive(mutex_estado);
    }

    /*
     * Depressa so enquanto ha o que ver.
     *
     * Esta task conversa com o TMC pela UART de fio unico, e a 50 ms sao vinte
     * idas e voltas por segundo. Durante a busca do batente isso se justifica:
     * o StallGuard e o que decide onde fica a origem, e um atraso ali vira
     * origem no lugar errado.
     *
     * Com o eixo parado, nada disso muda — e cada leitura ainda carrega sua
     * chance de falhar no CRC, que e o que faz o contador de erros subir sem
     * ninguem ter mexido em nada. Meio segundo entre leituras reduz o trafego
     * nesse barramento em dez vezes, e o unico custo e a tela demorar meio
     * segundo para mostrar uma corrente que acabou de ser gravada.
     */
    const bool trabalhando = eixo.ocupado() || rotinas.ocupado();

    vTaskDelayUntil(&ultimo, pdMS_TO_TICKS(trabalhando ? 50 : 500));
  }
}

/**
 * @brief Conduz a rampa de aceleracao do eixo.
 *
 * Esta task nao gera pulso nenhum. Os pulsos saem da interrupcao do
 * temporizador, que e curta e nao decide nada: alterna o pino, conta o passo e
 * encerra ao esgotar o deslocamento pedido.
 *
 * O que sobra para ca e o que muda devagar — a velocidade. Acelerar e frear
 * acontecem na escala de milissegundos, nao de microssegundos, e uma task que
 * acorda a cada poucos milissegundos da conta com folga. Tambem e aqui que o
 * espelho da posicao e atualizado, para que a telemetria acompanhe o movimento
 * sem precisar consultar o eixo a cada envio.
 */
static void task_eixo(void *param)
{
  (void)param;

  TickType_t ultimo       = xTaskGetTickCount();
  bool       andava       = false;
  bool       rodava       = false;
  bool       ligado_antes = false;

  for (;;)
  {
    eixo.processar(Eixo::PERIODO_MS);
    rotinas.processar(Eixo::PERIODO_MS);

    // O espelho so e escrito enquanto ha movimento, mais uma vez logo depois
    // que ele termina. Parado, nao ha o que atualizar, e tomar o mutex a cada
    // ciclo so disputaria com quem tem o que fazer.
    //
    // A excecao e o motor ligar ou desligar com o eixo parado. A tara, a
    // calibracao e o desligamento automatico soltam o motor sem movimento
    // nenhum, e sem esta conferencia a telemetria seguia anunciando "mot":1 —
    // o painel mostrava energizado um motor que ja estava solto. Vigiar a
    // troca aqui cobre quem quer que tenha mexido, sem cada comando precisar
    // lembrar de espelhar.
    const bool anda   = eixo.ocupado() || rotinas.ocupado();
    const bool ligado = eixo.habilitado();

    // A troca so conta como vista depois de espelhada. Sem o mutex o espelho
    // nao e escrito, e marcar a troca assim mesmo faria a telemetria perde-la
    // de vez — o proximo ciclo nao veria diferenca nenhuma para corrigir.
    if ((anda || andava || ligado != ligado_antes) && espelhar_eixo())
      ligado_antes = ligado;

    andava = anda;

    // Uma rotina que termina pode ter mudado a origem, a posicao do prato e o
    // limite de curso. Quem grava nao e esta task: uma escritura de flash
    // bloqueia por dezenas de milissegundos, e esta roda a cada cinco
    // conduzindo a rampa do eixo.
    const bool roda = rotinas.ocupado();

    if (rodava && !roda)
    {
      gravar_eixo_pendente = true;
      fim_rotina_pendente  = true;
    }

    rodava = roda;

    vTaskDelayUntil(&ultimo, pdMS_TO_TICKS(Eixo::PERIODO_MS));
  }
}

/**
 * @brief Leitura dos sensores no barramento I2C.
 *
 * Esta e a unica task que usa o barramento I2C. Manter um unico dono do
 * barramento dispensa mutex e evita transacoes intercaladas entre os quatro
 * dispositivos conectados.
 */
/// Pede a task_sensores que recomece a janela de minimo e maximo.
static volatile bool reiniciar_extremos = false;

static void task_sensores(void *param)
{
  (void)param;

  TickType_t ultimo = xTaskGetTickCount();

  /*
   * O ambiente nao e lido a cada volta.
   *
   * O BME280 responde em segundos, se autoaquece, e a sala muda em minutos.
   * Le-lo cinco vezes por segundo gastava I2C e calor — calor ao lado da
   * celula de carga, que e justamente o que faz o zero derivar — para produzir
   * um numero que ninguem olha nessa velocidade.
   *
   * Os INA226 continuam a cada volta. Nao e desperdicio: deles sai o pico de
   * corrente da janela, e so quem amostra depressa consegue flagrar o que
   * acontece entre dois envios.
   */
  constexpr uint8_t VOLTAS_AMBIENTE = 25;   // 25 x 200 ms = 5 s
  uint8_t volta_ambiente = 0;

  bool  janela_aberta = false;
  float i24_mx = 0;
  float i5_mx  = 0;

  float _temp = 0.0f, _umid = 0.0f, _pres = 0.0f;

  while (true)
  {
    // read_current() devolve amperes. A conversao para miliamperes acontece
    // aqui e so aqui; daqui para frente o valor viaja em mA ate a tela.
    float _v24 = ina24.read_voltage();
    float _i24 = ina24.read_current();
    float _v5  = ina5.read_voltage();
    float _i5  = ina5.read_current();

    const float i24_ma = _i24 * 1000.0f;
    const float i5_ma  = _i5  * 1000.0f;

    if (reiniciar_extremos || !janela_aberta)
    {
      reiniciar_extremos = false;
      janela_aberta      = true;

      i24_mx = i24_ma;
      i5_mx  = i5_ma;
    }
    else
    {
      if (i24_ma > i24_mx) i24_mx = i24_ma;
      if (i5_ma  > i5_mx)  i5_mx  = i5_ma;
    }

    if (volta_ambiente == 0)
    {
      // Uma leitura so traz os tres valores, da mesma medida. Sem sensor,
      // saem NAN, como antes.
      float pres_pa = NAN;
      bme.ler(_temp, _umid, pres_pa);
      _pres = pres_pa / 100.0f;
    }

    volta_ambiente = (uint8_t)((volta_ambiente + 1) % VOLTAS_AMBIENTE);

    if (xSemaphoreTake(mutex_estado, pdMS_TO_TICKS(50)) == pdTRUE)
    {
      estado.v24 = _v24;  estado.i24_ma = i24_ma;  estado.p24 = _v24 * _i24;
      estado.v5  = _v5;   estado.i5_ma  = i5_ma;   estado.p5  = _v5  * _i5;

      estado.i24_ma_max = i24_mx;
      estado.i5_ma_max  = i5_mx;

      estado.temp = _temp; estado.umid = _umid; estado.pres = _pres;
      xSemaphoreGive(mutex_estado);
    }

    // vTaskDelayUntil mantem o periodo fixo. vTaskDelay acumularia o tempo de
    // execucao da task como desvio, e o periodo real seria maior que 200 ms.
    vTaskDelayUntil(&ultimo, pdMS_TO_TICKS(200));
  }
}

/**
 * @brief Quanto o eixo fica energizado depois de parar, em milissegundos.
 *
 * O bastante para a frenagem terminar de assentar o mecanismo, e pouco o
 * bastante para nao contaminar a leitura que vem logo depois. Na sequencia de
 * medicao, a primeira coisa depois de cada deslocamento e uma tara ou uma
 * leitura, e as duas querem o motor fora do circuito.
 */
static constexpr uint32_t REPOUSO_ATE_SOLTAR_MS = 300;

/**
 * @brief Desenergiza o motor quando o eixo esta parado.
 *
 * Energizado, o motor perturba a leitura da celula de carga mesmo sem girar:
 * a corrente de retencao circula nas bobinas o tempo todo, e o valor no visor
 * da forca muda conforme ela. Antes ele ficava ligado entre um movimento e
 * outro, e quem olhava a tela via a forca andar sem nada ter acontecido na
 * bancada.
 *
 * Soltar parado nao custa nada aqui. O fuso T8 e autotravante, entao o
 * mecanismo nao se move sozinho, e a referencia continua valendo — o que a
 * perde e desenergizar em movimento, e isso esta descartado pela condicao. O
 * proximo comando de movimento energiza de novo antes de dar o primeiro passo.
 *
 * Roda nesta task, e nao na do eixo, de proposito. Um comando de movimento
 * energiza e em seguida manda andar; se outra task pudesse soltar o motor
 * entre as duas coisas, o movimento seria recusado com "eixo solto" e o ensaio
 * cairia no meio. Aqui, a decisao de soltar e os comandos acontecem um depois
 * do outro, nunca intercalados.
 *
 * Nao ha excecao. Existia um comando para travar o eixo energizado parado, e
 * ele saiu: nada nesta bancada precisa de torque de retencao — o fuso segura
 * sozinho —, e um motor energizado parado e exatamente o que faz a forca no
 * visor andar sem motivo.
 */
static void soltar_motor_ocioso(void)
{
  static bool     contando     = false;
  static uint32_t parado_desde = 0;

  const bool ocioso = eixo.habilitado()
                   && !eixo.ocupado()
                   && !rotinas.ocupado();

  if (!ocioso)
  {
    contando = false;
    return;
  }

  const uint32_t agora = agora_ms();

  if (!contando)
  {
    contando     = true;
    parado_desde = agora;
    return;
  }

  if (agora - parado_desde < REPOUSO_ATE_SOLTAR_MS) return;

  contando = false;

  // O espelho para a telemetria sai da task do eixo, que acompanha a troca.
  eixo.habilitar(false);
}

/**
 * @brief Conta ao PC como a ultima rotina terminou.
 *
 * Sem pedido do PC, no formato de uma confirmacao: {"ack":"rotina", ...}. A
 * confirmacao do comando chega quando a rotina e ACEITA, e ate aqui o fim so
 * se via pela telemetria, que diz que a rotina parou mas nao por que. O PC
 * esperava 45 s e anunciava "nao achou o fim de curso" quando o motivo real
 * era outro — o limiar alto demais, por exemplo, que a placa sabia desde o
 * primeiro segundo.
 */
static void avisar_fim_rotina(void)
{
  StaticJsonDocument<192> doc;

  doc["ack"] = "rotina";
  doc["ok"]  = rotinas.ultimo_ok();

  // O texto vai em "err" quando e falha, como em qualquer recusa, e em "res"
  // quando deu certo — para ninguem ler um sucesso como erro.
  if (rotinas.ultimo_ok()) doc["res"] = rotinas.ultimo_resultado();
  else                     doc["err"] = rotinas.ultimo_resultado();

  std::string saida;
  serializeJson(doc, saida);
  enviar_linha(saida);
}

/**
 * @brief Tira espacos e quebras de linha das pontas.
 */
static void aparar(std::string &texto)
{
  const char *brancos = " \t\r\n\v\f";

  const size_t ini = texto.find_first_not_of(brancos);
  if (ini == std::string::npos)
  {
    texto.clear();
    return;
  }

  const size_t fim = texto.find_last_not_of(brancos);
  texto = texto.substr(ini, fim - ini + 1);
}

/**
 * @brief Recepcao e interpretacao dos comandos vindos do PC.
 */
static void task_comando(void *param)
{
  (void)param;

  while (true)
  {
    // Antes de ler o proximo comando, e nao depois: varios ramos abaixo
    // terminam em continue e pulariam qualquer coisa colocada no fim do laco.
    soltar_motor_ocioso();

    if (fim_rotina_pendente)
    {
      fim_rotina_pendente = false;
      avisar_fim_rotina();
    }

    std::string linha;

    if (porta_usb::ler_linha(linha))
    {
      aparar(linha);

      if (linha.length() == 0)
      {
        continue;
      }

      StaticJsonDocument<256> doc;

      if (deserializeJson(doc, linha) != DeserializationError::Ok)
      {
        enviar_ack("?", false, "json invalido");
        continue;
      }

      const char *cmd = doc["cmd"] | "";

      // ------------------------------------------------------------------
      if (strcmp(cmd, "led") == 0)
      {
        uint8_t r = doc["r"] | 0;
        uint8_t g = doc["g"] | 0;
        uint8_t b = doc["b"] | 0;

        led.cor(r, g, b);

        enviar_ack("led", true);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "off") == 0)
      {
        // Parada de seguranca: corta os pulsos e desenergiza as bobinas. Com o
        // eixo parado nao custa a referencia; em movimento, custa, e quem
        // marca isso e o proprio eixo.
        //
        // Parado, o motor ja se solta sozinho em REPOUSO_ATE_SOLTAR_MS. Este
        // comando continua servindo para soltar na hora.
        eixo.desligar();

        espelhar_eixo();
        enviar_ack("off", true);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "zero") == 0)
      {
        // Referenciamento manual. Nao movimenta nada: apenas adota a posicao
        // atual como origem. O operador leva o mecanismo ao ponto de partida
        // antes, com a mao ou com os comandos de deslocamento.
        if (!eixo.definir_zero())
        {
          enviar_ack("zero", false, eixo.ultima_recusa());
          continue;
        }

        // As posicoes de trabalho eram contadas da origem anterior. Com uma
        // origem escolhida a mao, em lugar arbitrario, aqueles numeros passam a
        // apontar para outros pontos do mecanismo — e junto com eles o limite
        // de curso. Esquecer e a unica saida honesta.
        //
        // Isso nao acontece no referenciamento automatico: ali a origem e um
        // batente rigido, sempre o mesmo ponto fisico, e as posicoes continuam
        // valendo.
        rotinas.esquecer_posicoes();

        // Mas a origem passa a valer: aqui quem garante que o eixo esta no
        // ponto de partida e o operador, e nao um batente.
        rotinas.adotar_origem_manual();

        salvar_ajustes_eixo();
        espelhar_eixo();
        enviar_ack("zero", true);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "mover") == 0)
      {
        // Aceita deslocamento relativo em "passos" ou destino absoluto em
        // "para". Os limites de curso sao conferidos antes de o motor se mexer.
        const uint16_t sps = doc["sps"] | (uint16_t)Eixo::SPS_PADRAO;

        if (sps > SPS_MAXIMO)
        {
          enviar_ack("mover", false, "sps acima do limite");
          continue;
        }

        // Pedir deslocamento implica querer o eixo energizado. Recusar por
        // estar solto obrigaria o operador a habilitar em outro painel antes
        // de cada toque, sem nada ganhar com isso. Terminado o movimento, ele
        // se solta sozinho de novo.
        eixo.habilitar(true);

        bool aceito;

        if (doc.containsKey("para"))
        {
          aceito = eixo.mover_para((int32_t)(doc["para"] | 0), sps);
        }
        else
        {
          const int32_t passos = doc["passos"] | 0;

          if (passos == 0)
          {
            enviar_ack("mover", false, "deslocamento nulo");
            continue;
          }

          aceito = eixo.mover(passos, sps);
        }

        if (!aceito)
        {
          enviar_ack("mover", false, eixo.ultima_recusa());
          continue;
        }

        espelhar_eixo();
        enviar_ack("mover", true);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "parar") == 0)
      {
        // Parada com rampa preserva a posicao: os passos da frenagem sao
        // contados como quaisquer outros. A parada abrupta nao preserva, e por
        // isso marca a referencia como suspeita.
        if (doc["agora"] | false) eixo.abortar();
        else                      eixo.parar();

        espelhar_eixo();
        enviar_ack("parar", true);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "sentido") == 0)
      {
        // Qual lado o eixo anda com deslocamento positivo depende de como as
        // bobinas chegam ao driver, o que nenhum software descobre sozinho.
        // Determinado uma vez na bancada, o ajuste fica gravado e vale depois
        // de qualquer regravacao do firmware.
        if (!eixo.inverter_sentido(doc["inv"] | false))
        {
          enviar_ack("sentido", false, eixo.ultima_recusa());
          continue;
        }

        salvar_ajustes_eixo();
        espelhar_eixo();
        enviar_ack("sentido", true);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "referenciar") == 0)
      {
        // Procura o batente rigido, afasta-se dele e marca a origem ali. A
        // corrente cai durante a busca e os limites de curso ficam suspensos,
        // porque o movimento vai justamente para fora da faixa conhecida.
        const int8_t   sentido = (int8_t)(doc["sentido"] | -1);
        const uint16_t sps     = doc["sps"]   | (uint16_t)Rotinas::SPS_REFERENCIA;
        const int32_t  recuo   = doc["recuo"] | (int32_t)Rotinas::RECUO_PADRAO;

        if (!rotinas.referenciar(sentido, sps, recuo))
        {
          enviar_ack("referenciar", false, rotinas.ultima_recusa());
          continue;
        }

        espelhar_eixo();
        enviar_ack("referenciar", true);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "pos") == 0)
      {
        // As duas posicoes de trabalho, em milimetros contados da origem.
        //
        // Ficam na memoria nao volatil da placa, como a calibracao da celula,
        // porque sao medidas da estrutura e nao parametros de ensaio: mudam se
        // a bancada for desmontada, e nao de um protetor para outro.
        if (!doc.containsKey("afastada") || !doc.containsKey("medicao"))
        {
          enviar_ack("pos", false, "faltam afastada e medicao, em mm");
          continue;
        }

        const float afastada_mm = doc["afastada"] | 0.0f;
        const float medicao_mm  = doc["medicao"]  | 0.0f;

        if (!rotinas.definir_posicoes(Eixo::mm_para_passos(afastada_mm),
                                      Eixo::mm_para_passos(medicao_mm)))
        {
          enviar_ack("pos", false, rotinas.ultima_recusa());
          continue;
        }

        salvar_ajustes_eixo();
        espelhar_eixo();

        StaticJsonDocument<192> resp;
        resp["ack"]      = "pos";
        resp["ok"]       = true;
        resp["afastada"] = rotinas.posicao_afastada();
        resp["medicao"]  = rotinas.posicao_medicao();

        std::string saida;
        serializeJson(resp, saida);
        enviar_linha(saida);
        continue;
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "posclear") == 0)
      {
        // Esquece as duas e desliga o limite de curso junto: o teto e derivado
        // da posicao de medicao, entao sem ela seria um numero orfao que ainda
        // pareceria proteger alguma coisa.
        rotinas.esquecer_posicoes();

        salvar_ajustes_eixo();
        espelhar_eixo();
        enviar_ack("posclear", true);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "ciclar") == 0)
      {
        // Vai e volta entre duas posicoes. Roda na placa, e nao no PC, para
        // que a sequencia nao dependa do enlace USB ficar de pe do comeco ao
        // fim — sao doze ciclos por amostra, e parar no meio invalida o
        // condicionamento.
        const int32_t  a      = doc["a"]     | 0;
        const int32_t  b      = doc["b"]     | 0;
        const uint16_t n      = doc["n"]     | (uint16_t)12;
        const uint32_t pausa  = doc["pausa"] | (uint32_t)0;
        const uint16_t sps    = doc["sps"]   | (uint16_t)Eixo::SPS_PADRAO;

        if (sps > SPS_MAXIMO)
        {
          enviar_ack("ciclar", false, "sps acima do limite");
          continue;
        }

        if (!rotinas.ciclar(a, b, n, pausa, sps))
        {
          enviar_ack("ciclar", false, rotinas.ultima_recusa());
          continue;
        }

        espelhar_eixo();
        enviar_ack("ciclar", true);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "cancelar") == 0)
      {
        rotinas.cancelar();

        espelhar_eixo();
        enviar_ack("cancelar", true);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "corrref") == 0)
      {
        // Corrente usada durante a busca do batente, mais baixa que a de
        // trabalho. Mexer nela muda a carga de repouso do StallGuard, entao o
        // limiar medido deixa de valer e precisa ser remedido.
        const uint16_t ma = tmc.set_corrente_referencia(
            (uint16_t)(doc["ma"] | (uint16_t)TMCDriver::CORRENTE_REFERENCIA_MA));

        salvar_ajustes_eixo();

        StaticJsonDocument<96> resp;
        resp["ack"]      = "corrref";
        resp["ok"]       = true;
        // "ma", como na confirmacao da corrente de ensaio. Saia como
        // "corrente", campo que o PC nao le, e a tela dizia so "ajustada",
        // sem o valor que a placa adotou.
        resp["ma"]       = ma;

        std::string saida;
        serializeJson(resp, saida);
        enviar_linha(saida);
        continue;
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "sg") == 0)
      {
        // Limiar de disparo do StallGuard. O chip compara a carga com o DOBRO
        // deste valor, entao o ponto de disparo e 2 x limiar.
        if (!tmc.presente())
        {
          enviar_ack("sg", false, "driver sem resposta");
          continue;
        }

        if (doc.containsKey("thrs"))
        {
          tmc.set_sgthrs((uint8_t)(doc["thrs"] | 25));
          salvar_ajustes_eixo();
        }

        StaticJsonDocument<96> resp;
        resp["ack"]  = "sg";
        resp["ok"]   = true;
        resp["thrs"] = tmc.sgthrs();

        std::string saida;
        serializeJson(resp, saida);
        enviar_linha(saida);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "corrente") == 0)
      {
        // A corrente e a protecao do mecanismo enquanto o curso nao e
        // conhecido: reduzida, o motor escorrega e chia ao encostar em algo,
        // em vez de forcar o conjunto ate quebrar alguma coisa.
        if (!tmc.presente())
        {
          enviar_ack("corrente", false, "driver sem resposta");
          continue;
        }

        tmc.set_corrente((uint16_t)(doc["ma"] | 0));
        salvar_ajustes_eixo();

        if (xSemaphoreTake(mutex_estado, pdMS_TO_TICKS(50)) == pdTRUE)
        {
          estado.corrente_ma = tmc.corrente();
          xSemaphoreGive(mutex_estado);
        }

        StaticJsonDocument<96> resp;
        resp["ack"] = "corrente";
        resp["ok"]  = true;
        resp["ma"]  = tmc.corrente();

        std::string saida;
        serializeJson(resp, saida);
        enviar_linha(saida);
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "tmcping") == 0)
      {
        const bool ok = tmc.testar_comunicacao();

        /*
         * Testar o driver reescreve a configuracao e confere.
         *
         * O botao ja existia e so perguntava se o chip respondia. Responder e
         * pouco: o chip pode responder perfeitamente e ainda assim estar na
         * divisao de microstep errada, porque aquela escrita se perdeu no
         * boot. Entao aqui ele reescreve tudo e le de volta, com o eixo
         * parado, que e quando isso e seguro.
         */
        bool escala_ok = tmc.microstep_ok();

        if (ok && !eixo.ocupado()) escala_ok = tmc.reconfigurar();

        StaticJsonDocument<192> resp;
        resp["ack"]     = "tmcping";
        resp["ok"]      = ok;
        resp["versao"]  = tmc.versao();
        resp["mstep"]   = tmc.microstep();
        resp["mstepok"] = escala_ok;
        resp["tent"]    = tmc.tentativas_config();

        std::string saida;
        serializeJson(resp, saida);
        enviar_linha(saida);
      }
      else if (strcmp(cmd, "btnreset") == 0)
      {
        // A contagem pertence a task dos botoes, que a mantem em memoria
        // propria. Zerar daqui criaria um segundo dono para o mesmo dado.
        zerar_botoes = true;

        enviar_ack("btnreset", true);
      }
      else if (strcmp(cmd, "cal") == 0)
      {
        // Massa de referencia em gramas. A grandeza de referencia e a massa
        // porque e o que existe como padrao rastreavel na bancada; a forca e
        // derivada dela.
        const float massa_g = doc["g"] | 0.0f;

        // Motor desligado, pela mesma razao da tara: energizado ele perturba a
        // leitura, e uma escala apurada assim erra todas as medicoes.
        //
        // Nunca no meio de uma rotina, nem na pausa entre duas pernas: ali o
        // eixo esta parado, mas a perna seguinte ia encontrar o motor solto e
        // seria recusada.
        const bool em_rotina = rotinas.ocupado();

        if (!eixo.ocupado() && !em_rotina) eixo.habilitar(false);

        if (massa_g <= 0.0f)
        {
          enviar_ack("cal", false, "massa invalida");
        }
        else if (eixo.ocupado())
        {
          enviar_ack("cal", false, "o eixo esta em movimento");
        }
        else if (em_rotina)
        {
          enviar_ack("cal", false, "rotina em andamento");
        }
        else if (medidor.calibrar(massa_g))
        {
          StaticJsonDocument<192> resp;
          resp["ack"]    = "cal";
          resp["ok"]     = true;
          resp["escala"] = medidor.escala();
          resp["zero"]   = medidor.zero();

          std::string saida;
          serializeJson(resp, saida);
          enviar_linha(saida);
        }
        else
        {
          enviar_ack("cal", false, "variacao insuficiente: massa apoiada?");
        }
      }
      else if (strcmp(cmd, "calclear") == 0)
      {
        medidor.limpar();
        enviar_ack("calclear", true);
      }
      else if (strcmp(cmd, "tare") == 0)
      {
        /*
         * O motor sai de cena antes da tara.
         *
         * Energizado, ele perturba a leitura da celula — o zero apurado com o
         * motor ligado nao e o zero da bancada em repouso, e o erro entra em
         * todas as medicoes seguintes. Com o eixo parado, desligar nao custa
         * nada: o fuso e autotravante e a referencia fica de pe.
         */
        if (eixo.ocupado())
        {
          enviar_ack("tare", false, "o eixo esta em movimento");
        }
        else if (rotinas.ocupado())
        {
          // Parado na pausa entre duas pernas de uma rotina, o eixo nao esta em
          // movimento — mas soltar o motor ali faria a perna seguinte ser
          // recusada com o motor solto.
          enviar_ack("tare", false, "rotina em andamento");
        }
        else
        {
          eixo.habilitar(false);

          // A tara acontece dentro da task de forca, que e a dona do ADC.
          // Aqui so se agenda; o desfecho sai de la.
          medidor.pedir_tara((uint8_t)(doc["amostras"] | 50));

          StaticJsonDocument<96> resp;
          resp["ack"] = "tare";
          resp["ok"]  = true;
          resp["est"] = "iniciada";

          std::string saida;
          serializeJson(resp, saida);
          enviar_linha(saida);
        }
      }
      // ------------------------------------------------------------------
      else if (strcmp(cmd, "ping") == 0)
      {
        StaticJsonDocument<224> resp;
        resp["ack"] = "ping";
        resp["ok"]  = true;
        resp["fw"]     = FW_VERSION_STR;
        resp["hw"]     = HW_VERSION_STR;
        resp["cal"]    = medidor.calibrada() ? 1 : 0;
        resp["escala"] = medidor.escala();
        resp["zero"]   = medidor.zero();

        // A escala do mecanismo vem da placa, e nao de um ajuste no PC.
        //
        // Ela e consequencia do motor, do microstep e do passo do fuso, que
        // sao constantes de compilacao aqui. Tendo o numero em dois lugares,
        // nada garantiria que concordassem — e um desacordo de fator quatro
        // entre eles nao apareceria na tela, so na bancada.
        resp["passosmm"] = (float)Eixo::PASSOS_POR_MM;
        resp["cursomm"]  = (float)Eixo::CURSO_MM;

        // A escala so vale se o chip estiver na divisao certa, entao os
        // passos por milimetro nunca viajam sozinhos.
        resp["mstep"]    = (uint8_t)Eixo::MICROSTEP;

        // Capacidade do buffer de saida que o driver da USB alocou. Zero quer
        // dizer que a USB nao foi instalada — e ai esta linha nem chegaria.
        resp["txbuf"]    = (int)porta_usb::buffer_saida();

        // Memoria livre, para a pergunta "isso custou RAM?" ter resposta
        // medida em vez de garantia minha. O minimo historico importa mais que
        // o atual: e o pior momento desde que a placa ligou.
        resp["heap"]     = (uint32_t)heap_caps_get_free_size(MALLOC_CAP_INTERNAL);
        resp["heapmin"]  = (uint32_t)heap_caps_get_minimum_free_size(MALLOC_CAP_INTERNAL);

        std::string saida;
        serializeJson(resp, saida);
        enviar_linha(saida);
      }
      // ------------------------------------------------------------------
      else
      {
        enviar_ack(cmd, false, "comando desconhecido");
      }
    }

    vTaskDelay(pdMS_TO_TICKS(10));
  }
}

/**
 * @brief Envio periodico da telemetria.
 */
static void task_telemetria(void *param)
{
  (void)param;

  TickType_t ultimo = xTaskGetTickCount();
  uint8_t    volta  = 0;

  while (true)
  {
    Estado copia;

    if (xSemaphoreTake(mutex_estado, pdMS_TO_TICKS(50)) != pdTRUE)
    {
      // Sem o estado nao ha telemetria a enviar.
      //
      // O que havia aqui era pior do que nao enviar: a copia seguia adiante
      // zerada e virava um pacote impecavelmente valido e inteiramente falso.
      // Do outro lado nao ha como distinguir isso de uma leitura real, e a
      // interface mostrava tensao em zero, contagem em zero, posicao em zero,
      // por um quadro, voltando ao normal no seguinte.
      //
      // Pular o envio e honesto: o PC segura o ultimo valor bom e o contador
      // de pulados conta a historia.
      telemetria_pulada = telemetria_pulada + 1;
      vTaskDelayUntil(&ultimo, pdMS_TO_TICKS(200));
      continue;
    }

    copia = estado;
    xSemaphoreGive(mutex_estado);

    /*
     * Duas linhas, duas cadencias.
     *
     * A perda no enlace e por PACOTE USB, nao por linha: medido na bancada,
     * 0,72 % de cada pacote de 64 bytes. Uma linha unica de 632 bytes
     * atravessa dez pacotes e perde 7 % das vezes; uma de 210 atravessa quatro
     * e perde 2,9 %. Encurtar o que vai depressa e o que mais protege a
     * medicao.
     *
     * O criterio da divisao nao e importancia, e o que se perde entre duas
     * leituras. Vai na rapida o que o PC USA PARA DECIDIR — a forca, que e a
     * medicao; a posicao, que diz quando a fase termina; as travas, que
     * derrubam a amostra — e o que descreve evento curto demais para 1 Hz: a
     * carga do StallGuard durante a busca e o andamento da tara.
     *
     * Vai na lenta tudo que muda devagar ou que so se olha de vez em quando.
     * Medido em 5.884 quadros do registro dele, a configuracao inteira muda em
     * 1,5 % dos quadros, e os barramentos mudam todo quadro — mas no ultimo
     * digito, que e ruido, nao informacao.
     */
    const bool manda_lenta = (volta == 0);
    volta = (uint8_t)((volta + 1) % 5);

    // ---------------------------------------------------------------------
    // Linha rapida, 5 Hz
    // ---------------------------------------------------------------------
    {
      StaticJsonDocument<512> doc;

      doc["tp"] = 1;
      doc["t"]  = agora_ms();

      // A medicao
      doc["forca"] = round(copia.forca_n * 1000.0) / 1000.0;
      doc["massa"] = round(copia.massa_g * 100.0) / 100.0;
      doc["sat"]   = copia.saturado ? 1 : 0;

      // O eixo: e por ele que o ensaio sabe quando a fase terminou
      doc["pos"]  = copia.pos;
      doc["dest"] = copia.pos_dest;
      doc["mov"]  = copia.movendo ? 1 : 0;
      doc["sps"]  = copia.mot_sps;
      doc["mot"]  = copia.mot_en ? 1 : 0;

      // As travas que derrubam a amostra. Sao poucos bytes e decidem
      // seguranca: a 1 Hz, o eixo andaria 2,5 mm antes de alguem reagir.
      doc["refok"]   = copia.ref_ok ? 1 : 0;
      doc["susp"]    = copia.pos_suspeita ? 1 : 0;
      doc["poson"]   = copia.pos_ok ? 1 : 0;
      doc["mstepok"] = copia.microstep_ok ? 1 : 0;

      // Eventos curtos: a busca do batente dura segundos, a tara dura cinco.
      doc["rot"]     = copia.rot_estado;
      doc["tarando"] = copia.tarando ? 1 : 0;
      doc["tarapct"] = copia.tara_prog;
      doc["sg"]      = copia.sg;
      doc["sgok"]    = copia.sg_valido ? 1 : 0;
      doc["tstep"]   = copia.tstep;
      doc["diag"]    = copia.diag ? 1 : 0;

      std::string saida;
      serializeJson(doc, saida);
      enviar_linha(saida);
    }

    if (!manda_lenta)
    {
      vTaskDelayUntil(&ultimo, pdMS_TO_TICKS(200));
      continue;
    }

    // ---------------------------------------------------------------------
    // Linha lenta, 1 Hz
    // ---------------------------------------------------------------------
    {
      StaticJsonDocument<1024> doc;

      doc["tp"]    = 2;
      doc["t"]     = agora_ms();
      doc["pul"]   = telemetria_pulada;

      // Diagnostico da celula: contadores e o numero cru do conversor
      doc["cal"]   = copia.calibrada ? 1 : 0;
      doc["desc"]  = copia.descartadas;
      doc["peso"]  = copia.peso;
      doc["bruto"] = copia.peso_bruto;
      doc["conv"]  = copia.conversoes;

      /*
       * Barramentos: ultimo valor, e o pico de corrente da janela.
       *
       * O pico e o motivo de isto poder sair da cadencia rapida sem perder
       * nada: um pico sob carga dura milissegundos, e guardando o maximo desde
       * o ultimo envio o que acontece ENTRE duas leituras aparece.
       */
      doc["v24"]    = round(copia.v24 * 1000.0) / 1000.0;
      doc["p24"]    = round(copia.p24 * 1000.0) / 1000.0;
      doc["i24ma"]  = round(copia.i24_ma * 100.0) / 100.0;
      doc["i24mx"]  = round(copia.i24_ma_max * 100.0) / 100.0;

      doc["v5"]     = round(copia.v5 * 1000.0) / 1000.0;
      doc["p5"]     = round(copia.p5 * 1000.0) / 1000.0;
      doc["i5ma"]   = round(copia.i5_ma * 100.0) / 100.0;
      doc["i5mx"]   = round(copia.i5_ma_max * 100.0) / 100.0;

      // Ambiente: o sensor responde em segundos e a sala, em minutos
      doc["temp"] = round(copia.temp * 100.0) / 100.0;
      doc["umid"] = round(copia.umid * 100.0) / 100.0;
      doc["pres"] = round(copia.pres * 100.0) / 100.0;

      // Driver: configuracao e falha latchada
      doc["tmc"]    = copia.tmc_ok ? 1 : 0;
      doc["terr"]   = copia.tmc_falhas;
      doc["mstep"]  = copia.microstep;
      doc["ma"]     = copia.corrente_ma;
      doc["corref"] = copia.corrente_ref;
      doc["sgt"]    = copia.sgthrs;
      doc["sglv"]   = copia.sg_livre;
      doc["sgerr"]  = copia.sg_erros;

      // Rotina e botoes. Nenhum aperto se perde a 1 Hz: a placa conta.
      doc["rfez"] = copia.rot_feitos;
      doc["rtot"] = copia.rot_total;
      doc["btn"]  = copia.botoes;

      JsonArray bc = doc.createNestedArray("bc");
      for (uint8_t i = 0; i < 4; i++) bc.add(copia.btn_cont[i]);

      // Limites e posicoes gravadas: mudam quando alguem manda mudar
      doc["inv"]   = copia.invertido ? 1 : 0;
      doc["pson"]  = copia.piso_on ? 1 : 0;
      doc["piso"]  = copia.piso;
      doc["tton"]  = copia.teto_on ? 1 : 0;
      doc["teto"]  = copia.teto;
      doc["afast"] = copia.pos_afastada;
      doc["medic"] = copia.pos_medicao;

      std::string saida;
      serializeJson(doc, saida);
      enviar_linha(saida);
    }

    // A janela do pico fecha junto com o envio que a carrega.
    reiniciar_extremos = true;

    vTaskDelayUntil(&ultimo, pdMS_TO_TICKS(200));   // 5 Hz
  }
}

// ---------------------------------------------------------------------------
// Inicializacao
// ---------------------------------------------------------------------------

extern "C" void app_main(void)
{
  /*
   * USB primeiro: e por ela que o PC conversa e que sai qualquer mensagem de
   * erro do sistema. O buffer de saida e alocado aqui, no tamanho pedido.
   */
  porta_usb::iniciar(BUFFER_SAIDA, BUFFER_ENTRADA);

  /*
   * O driver I2C do ESP-IDF avisa no console a cada transacao sem resposta.
   * Com um sensor ausente, isso seria uma linha a cada 200 ms na mesma USB do
   * programa do PC. A falha ja aparece de outro jeito: a leitura vem zerada e
   * o PC acusa o desvio.
   */
  esp_log_level_set("i2c.master", ESP_LOG_NONE);

  /*
   * Memoria nao volatil, onde estao a calibracao da celula e os ajustes do
   * eixo.
   *
   * Se ela nao abrir, NADA e apagado. O codigo de exemplo do ESP-IDF apaga a
   * particao nesse caso; aqui, apagar seria perder a calibracao. A bancada segue sem os ajustes (o PC mostra a celula
   * sem calibracao) e os dados continuam na flash para serem recuperados.
   */
  const esp_err_t nvs = nvs_flash_init();
  if (nvs != ESP_OK)
  {
    ESP_LOGE(TAG, "memoria nao volatil nao abriu (%s); nada foi apagado", esp_err_to_name(nvs));
  }

  mutex_estado = xSemaphoreCreateMutex();
  mutex_serial = xSemaphoreCreateMutex();

  // Barramento I2C
  if (!barramento_i2c::iniciar(PIN_SDA, PIN_SCL, 400000))
  {
    ESP_LOGE(TAG, "barramento I2C nao iniciou");
  }

  ina24.begin();
  ina5.begin();
  if (!bme.begin(ADDR_BME280))
  {
    ESP_LOGE(TAG, "BME280 nao respondeu");
  }

  // LED indicador
  led.begin();
  led.cor(0, 0, 0);

  // Eixo: configura os pinos e o temporizador. Comeca solto, por seguranca.
  //
  // O sentido de avanco e os limites de curso vem da memoria nao volatil. Sao
  // propriedades do mecanismo, nao do programa: perde-los a cada regravacao do
  // firmware poria o operador para redescobrir, no batente, de que lado o eixo
  // anda.
  nvs_eixo.abrir(NVS_EIXO, true);
  const bool    inv     = nvs_eixo.ler_bool("inv", false);
  const bool    piso_on = nvs_eixo.ler_bool("piso_on", true);
  const int32_t piso    = nvs_eixo.ler_i32("piso", 0);
  const bool    teto_on  = nvs_eixo.ler_bool("teto_on", false);
  const int32_t teto     = nvs_eixo.ler_i32("teto", 0);
  const uint16_t corr_op  = nvs_eixo.ler_u16("corr_op", TMCDriver::CORRENTE_PADRAO_MA);
  const uint16_t corr_ref = nvs_eixo.ler_u16("corr_ref", TMCDriver::CORRENTE_REFERENCIA_MA);
  const uint8_t  sg_nvs   = nvs_eixo.ler_u8("sgthrs", 25);
  const bool    pos_on   = nvs_eixo.ler_bool("pos_on", false);
  const int32_t afastada = nvs_eixo.ler_i32("afastada", 0);
  const int32_t medicao  = nvs_eixo.ler_i32("medicao", 0);
  nvs_eixo.fechar();

  eixo.begin(inv);
  eixo.definir_piso(piso_on, piso);
  eixo.definir_teto(teto_on, teto);

  // As posicoes voltam a valer, e com elas o limite de curso que sai da
  // posicao de medicao. Mas a contagem recomeca em zero onde o eixo estiver
  // agora, e esse zero nao corresponde a lugar nenhum do mecanismo — por isso
  // a referencia nasce suspeita, e o painel exige um referenciamento antes de
  // qualquer ensaio. Os numeros voltam a apontar para os pontos certos no
  // instante em que a origem for restabelecida no batente.
  if (pos_on) rotinas.definir_posicoes(afastada, medicao);

  // Os tres ajustes do motor, como estavam na ultima sessao. O limiar so e
  // aplicado ao chip quando ele responde; a corrente de referenciamento nao e
  // aplicada agora de proposito, porque so vale durante a busca do batente.
  tmc.set_corrente(corr_op);
  tmc.set_corrente_referencia(corr_ref);
  tmc.set_sgthrs(sg_nvs);

  // Criacao das tasks
  //
  // A task do eixo fica no nucleo 1, junto da de forca, porque e la que vive o
  // que depende de tempo. Ela so conduz a rampa e dorme entre um degrau e
  // outro: os pulsos saem pela interrupcao do temporizador, sem disputar o
  // escalonador com ninguem.
  xTaskCreatePinnedToCore(task_forca,      "Forca",      4096, NULL, 5, NULL, 1);
  xTaskCreatePinnedToCore(task_eixo,       "Eixo",       2560, NULL, 4, NULL, 1);
  xTaskCreatePinnedToCore(task_driver,     "Driver",     4096, NULL, 2, NULL, 0);
  xTaskCreatePinnedToCore(task_botoes,     "Botoes",     2560, NULL, 3, NULL, 0);
  xTaskCreatePinnedToCore(task_sensores,   "Sensores",   4096, NULL, 2, NULL, 0);
  xTaskCreatePinnedToCore(task_comando,    "Comando",    4096, NULL, 3, NULL, 0);
  // A telemetria sobe para a mesma prioridade das tasks com que disputa o
  // mutex do estado. Abaixo delas, era preterida a cada pedido e chegava a
  // estourar o tempo de espera.
  xTaskCreatePinnedToCore(task_telemetria, "Telemetria", 4096, NULL, 3, NULL, 0);
}

/*
 * Quando app_main() retorna, o ESP-IDF apaga a tarefa principal e libera a
 * pilha dela; as tarefas criadas acima continuam sob o escalonador do FreeRTOS.
 */
