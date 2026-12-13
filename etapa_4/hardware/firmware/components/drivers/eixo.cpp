#include "eixo.hpp"

#include "soc/gpio_reg.h"
#include "soc/soc.h"

#include "io.hpp"
#include "tempo.hpp"


/**
 * @brief Escreve em um pino por acesso direto ao registrador.
 *
 * gpio_set_level reside na flash, e chama-la de
 * dentro de uma interrupcao e arriscado: se a flash estiver ocupada —
 * gravando a calibracao em memoria nao volatil, por exemplo — a busca da
 * instrucao falha e o processador entra em excecao. Aqui a escrita e um unico
 * acesso a registrador, que vive na memoria interna e nao depende do cache.
 */
static inline void IRAM_ATTR __attribute__((always_inline))
escrever_pino(uint8_t pino, bool alto)
{
  if (pino < 32)
  {
    REG_WRITE(alto ? GPIO_OUT_W1TS_REG : GPIO_OUT_W1TC_REG, 1UL << pino);
  }
  else
  {
    REG_WRITE(alto ? GPIO_OUT1_W1TS_REG : GPIO_OUT1_W1TC_REG, 1UL << (pino - 32));
  }
}

Eixo::Eixo(uint8_t pin_step, uint8_t pin_dir, uint8_t pin_en)
  : pin_step_(pin_step),
    pin_dir_(pin_dir),
    pin_en_(pin_en)
{
}

void Eixo::begin(bool sentido_invertido)
{
  io_config_saida(pin_step_);
  io_escrever(pin_step_, false);

  io_config_saida(pin_dir_);

  // O TMC2209 e habilitado em nivel baixo; comeca solto.
  io_config_saida(pin_en_);
  io_escrever(pin_en_, true);
  habilitado_ = false;

  invertido_ = sentido_invertido;

  // O pino de sentido e escrito aqui, e nao deixado em um nivel qualquer.
  //
  // Deixa-lo em nivel baixo enquanto a variavel de sentido nasce positiva
  // punha os dois em desacordo, e como aplicar_sentido_ so escrevia o pino
  // quando o sentido mudava, o primeiro avanco nao chegava a corrigi-lo: o
  // eixo andava para um lado e a contagem somava para o outro. Com o eixo
  // parado numa extremidade do curso, isso leva direto ao batente.
  aplicar_sentido_(1);

  /*
   * Temporizador de uso geral do ESP-IDF (gptimer), contando em microssegundos.
   *
   * O contador anda desde ja e o alarme so e ligado quando ha movimento.
   * Parado, o temporizador nao dispara e nao custa nada.
   *
   * A interrupcao e alocada sem a opcao de rodar com a cache desligada:
   * durante uma gravacao na flash ela espera a gravacao terminar, em vez de
   * executar com a flash inacessivel.
   */
  gptimer_config_t cfg = {};
  cfg.clk_src       = GPTIMER_CLK_SRC_DEFAULT;
  cfg.direction     = GPTIMER_COUNT_UP;
  cfg.resolution_hz = 1000000;   // um tique por microssegundo

  if (gptimer_new_timer(&cfg, &timer_) != ESP_OK)
  {
    timer_ = nullptr;
    return;
  }

  gptimer_event_callbacks_t eventos = {};
  eventos.on_alarm = &Eixo::isr_estatica_;

  if (gptimer_register_event_callbacks(timer_, &eventos, this) != ESP_OK ||
      gptimer_enable(timer_) != ESP_OK ||
      gptimer_start(timer_) != ESP_OK)
  {
    gptimer_del_timer(timer_);
    timer_ = nullptr;
  }
}

// ---------------------------------------------------------------------------
// Interrupcao
// ---------------------------------------------------------------------------

bool IRAM_ATTR Eixo::isr_estatica_(gptimer_handle_t timer,
                                   const gptimer_alarm_event_data_t *evento,
                                   void *contexto)
{
  (void)timer;
  (void)evento;

  static_cast<Eixo *>(contexto)->ao_disparar_();

  return false;   // nenhuma tarefa precisa acordar por causa deste disparo
}

void IRAM_ATTR Eixo::ao_disparar_(void)
{
  portENTER_CRITICAL_ISR(&mux_);

  if (fase_ != Parado)
  {
    if (nivel_alto_)
    {
      escrever_pino(pin_step_, false);
      nivel_alto_ = false;

      // O passo se completa no ciclo, nao na borda. Contar aqui garante que o
      // pulso ja saiu inteiro quando a posicao avanca.
      posicao_ += sentido_;

      if (!sem_destino_)
      {
        if (restantes_ > 0) restantes_ = restantes_ - 1;

        // Encerrar aqui se limita a parar de pulsar. Desligar o alarme exige
        // uma chamada que reside na flash, o que nao se faz de dentro de uma
        // interrupcao: fica para a task, que o fara no proximo ciclo.
        if (restantes_ == 0) fase_ = Parado;
      }
    }
    else
    {
      escrever_pino(pin_step_, true);
      nivel_alto_ = true;
    }
  }

  portEXIT_CRITICAL_ISR(&mux_);
}

// ---------------------------------------------------------------------------
// Movimento
// ---------------------------------------------------------------------------

bool Eixo::iniciar_(int32_t passos, uint16_t sps, bool sem_destino)
{
  if (sps > SPS_MAXIMO) sps = SPS_MAXIMO;
  if (sps == 0)         sps = SPS_PADRAO;

  const int8_t sentido = (passos >= 0) ? 1 : -1;
  aplicar_sentido_(sentido);

  sps_alvo_  = sps;
  sps_atual_ = (sps < SPS_PARTIDA) ? sps : SPS_PARTIDA;

  portENTER_CRITICAL(&mux_);
  restantes_   = (passos >= 0) ? passos : -passos;
  sem_destino_ = sem_destino;
  nivel_alto_  = false;
  fase_        = (sps_atual_ < sps_alvo_) ? Acelerando : Regime;
  portEXIT_CRITICAL(&mux_);

  aplicar_cadencia_(sps_atual_);

  portENTER_CRITICAL(&mux_);
  alarme_ligado_ = true;
  ligar_alarme_();
  portEXIT_CRITICAL(&mux_);

  recusa_ = "";

  return true;
}

bool Eixo::mover(int32_t passos, uint16_t sps)
{
  if (!habilitado_) { recusa_ = "eixo solto";        return false; }
  if (ocupado())    { recusa_ = "eixo em movimento"; return false; }

  if (passos == 0)
  {
    recusa_ = "";
    return true;
  }

  // Os limites sao conferidos no destino, antes de o motor se mexer. Saturar
  // em silencio esconderia o erro — um sentido trocado ou um numero digitado
  // errado sairiam como movimento parcial, sem ninguem notar.
  const int32_t alvo = posicao_ + passos;

  if (piso_ativo_ && alvo < piso_) { recusa_ = "abaixo do limite inferior"; return false; }
  if (teto_ativo_ && alvo > teto_) { recusa_ = "acima do limite superior";  return false; }

  return iniciar_(passos, sps, false);
}

bool Eixo::mover_para(int32_t destino_abs, uint16_t sps)
{
  return mover(destino_abs - posicao_, sps);
}

bool Eixo::girar(int8_t sentido, uint16_t sps)
{
  if (!habilitado_) { recusa_ = "eixo solto";        return false; }
  if (ocupado())    { recusa_ = "eixo em movimento"; return false; }
  if (sentido == 0) { recusa_ = "sentido nulo";      return false; }

  // Havendo limite no sentido pedido, o giro vira um deslocamento ate ele: o
  // eixo freia e para no limite em vez de seguir indefinidamente contra o
  // batente.
  if (sentido > 0 && teto_ativo_) return mover(teto_ - posicao_, sps);
  if (sentido < 0 && piso_ativo_) return mover(piso_ - posicao_, sps);

  return iniciar_((sentido > 0) ? 1 : -1, sps, true);
}

void Eixo::parar(void)
{
  portENTER_CRITICAL(&mux_);

  if (fase_ != Parado)
  {
    // Abandonar o destino e o que distingue parar de chegar. Sem isso a rampa
    // apenas reduziria a velocidade e o eixo seguiria ate o ponto pedido, so
    // que devagar. O eixo para onde a frenagem terminar, e a posicao continua
    // sendo contada ate la.
    sem_destino_ = true;
    restantes_   = 0;
    fase_        = Desacelerando;
  }

  portEXIT_CRITICAL(&mux_);
}

void Eixo::abortar(void)
{
  const bool andava = ocupado();

  encerrar_();

  // Cortar os pulsos de uma vez deixa o rotor seguindo por inercia contra o
  // campo das bobinas. Ele pode escorregar alguns passos sem que nada seja
  // contado, e a posicao deixa de corresponder ao mecanismo.
  if (andava) suspeita_ = true;
}

void Eixo::desligar(void)
{
  abortar();
  habilitar(false);
}

void Eixo::encerrar_(void)
{
  portENTER_CRITICAL(&mux_);
  fase_        = Parado;
  restantes_   = 0;
  sem_destino_ = false;
  nivel_alto_  = false;
  portEXIT_CRITICAL(&mux_);

  portENTER_CRITICAL(&mux_);
  alarme_ligado_ = false;
  if (timer_ != nullptr) gptimer_set_alarm_action(timer_, nullptr);
  portEXIT_CRITICAL(&mux_);

  escrever_pino(pin_step_, false);

  sps_atual_ = 0;
  sps_alvo_  = 0;
}

// ---------------------------------------------------------------------------
// Rampa
// ---------------------------------------------------------------------------

int32_t Eixo::passos_para_frear_(void) const
{
  if (sps_atual_ <= SPS_PARTIDA) return 0;

  // A frenagem desce em degraus iguais, um a cada PERIODO_MS. O caminho
  // percorrido e a area sob essa escada: numero de degraus vezes a velocidade
  // media vezes a duracao de cada um.
  const uint32_t degraus = (sps_atual_ - SPS_PARTIDA + RAMPA_DEGRAU_SPS - 1)
                           / RAMPA_DEGRAU_SPS;
  const uint32_t media   = ((uint32_t)sps_atual_ + SPS_PARTIDA) / 2;

  return (int32_t)((media * degraus * PERIODO_MS) / 1000UL);
}

void Eixo::processar(uint32_t decorrido_ms)
{
  Fase    fase;
  int32_t restantes;
  bool    sem_destino;

  portENTER_CRITICAL(&mux_);
  fase        = fase_;
  restantes   = restantes_;
  sem_destino = sem_destino_;
  portEXIT_CRITICAL(&mux_);

  if (fase == Parado)
  {
    // A interrupcao conclui o movimento sozinha ao esgotar os passos, mas nao
    // desliga o alarme. Fazer isso aqui evita disparos ociosos.
    if (sps_atual_ != 0) encerrar_();
    return;
  }

  acumulado_ms_ += decorrido_ms;
  if (acumulado_ms_ < PERIODO_MS) return;
  acumulado_ms_ = 0;

  // Com destino definido, a frenagem comeca sozinha quando o que falta iguala
  // o que a propria frenagem vai consumir.
  if (!sem_destino && fase != Desacelerando && restantes <= passos_para_frear_())
  {
    fase = Desacelerando;
    portENTER_CRITICAL(&mux_);
    if (fase_ != Parado) fase_ = Desacelerando;
    portEXIT_CRITICAL(&mux_);
  }

  switch (fase)
  {
    case Acelerando:
      if (sps_atual_ + RAMPA_DEGRAU_SPS >= sps_alvo_)
      {
        sps_atual_ = sps_alvo_;
        portENTER_CRITICAL(&mux_);
        if (fase_ == Acelerando) fase_ = Regime;
        portEXIT_CRITICAL(&mux_);
      }
      else
      {
        sps_atual_ += RAMPA_DEGRAU_SPS;
      }

      aplicar_cadencia_(sps_atual_);
      break;

    case Desacelerando:
      if (sps_atual_ <= SPS_PARTIDA + RAMPA_DEGRAU_SPS)
      {
        // Chegou a velocidade minima. Num giro sem destino nao ha mais o que
        // esperar; com destino, os ultimos passos saem nesta cadencia.
        if (sem_destino)
        {
          encerrar_();
          return;
        }

        sps_atual_ = SPS_PARTIDA;
      }
      else
      {
        sps_atual_ -= RAMPA_DEGRAU_SPS;
      }

      aplicar_cadencia_(sps_atual_);
      break;

    case Regime:
    case Parado:
      break;
  }
}

void Eixo::aplicar_cadencia_(uint16_t sps)
{
  if (sps == 0 || timer_ == nullptr) return;

  // Sao dois disparos por passo, um para cada borda do pulso.
  const uint64_t meio_periodo_us = 1000000ULL / (2ULL * sps);

  // Muda o periodo, mas so liga o alarme se ele ja estava ligado. Quem liga
  // e iniciar_(), quem desliga e encerrar_().
  portENTER_CRITICAL(&mux_);
  meio_periodo_us_ = meio_periodo_us;
  if (alarme_ligado_) ligar_alarme_();
  portEXIT_CRITICAL(&mux_);
}

void Eixo::ligar_alarme_(void)
{
  if (timer_ == nullptr) return;

  // Recarga automatica em zero: o contador recomeca a cada disparo. Se o novo
  // periodo for menor que a contagem atual, o alarme dispara na hora.
  gptimer_alarm_config_t alarme = {};
  alarme.alarm_count                = meio_periodo_us_;
  alarme.reload_count               = 0;
  alarme.flags.auto_reload_on_alarm = true;

  gptimer_set_alarm_action(timer_, &alarme);
}

void Eixo::aplicar_sentido_(int8_t sentido)
{
  sentido_ = sentido;

  // O pino e escrito sempre, mesmo quando o sentido nao mudou. O atalho que
  // havia aqui — sair cedo se o sentido fosse o mesmo — abria espaco para o
  // pino e a variavel divergirem, e o custo de evita-lo e uma escrita por
  // movimento.
  const bool positivo = (sentido > 0);
  const bool nivel    = invertido_ ? !positivo : positivo;

  io_escrever(pin_dir_, nivel);

  // O TMC2209 exige que DIR esteja estavel nas proximidades das bordas de
  // STEP. Como esta funcao so e chamada com o eixo parado, basta uma folga
  // curta antes do primeiro pulso.
  espera_us(20);
}

// ---------------------------------------------------------------------------
// Posicao, sentido e limites
// ---------------------------------------------------------------------------

int32_t Eixo::posicao(void) const
{
  return posicao_;
}

int32_t Eixo::destino(void) const
{
  if (fase_ == Parado || sem_destino_) return posicao_;

  return posicao_ + (int32_t)sentido_ * restantes_;
}

bool Eixo::ocupado(void) const
{
  return fase_ != Parado;
}

bool Eixo::definir_zero(void)
{
  if (ocupado())
  {
    recusa_ = "eixo em movimento";
    return false;
  }

  // Os limites marcam pontos do mecanismo, nao numeros. Deslocando a origem,
  // eles acompanham, para continuarem guardando os mesmos lugares.
  const int32_t deslocamento = posicao_;

  if (piso_ativo_) piso_ -= deslocamento;
  if (teto_ativo_) teto_ -= deslocamento;

  posicao_  = 0;
  suspeita_ = false;
  recusa_   = "";

  return true;
}

bool Eixo::inverter_sentido(bool invertido)
{
  if (ocupado())
  {
    recusa_ = "eixo em movimento";
    return false;
  }

  invertido_ = invertido;

  // Reaplica para que o pino passe a refletir a nova convencao de imediato, e
  // nao so no proximo movimento.
  aplicar_sentido_(sentido_);

  recusa_ = "";

  return true;
}

void Eixo::definir_piso(bool ativo, int32_t valor)
{
  piso_ativo_ = ativo;
  piso_       = valor;
}

void Eixo::definir_teto(bool ativo, int32_t valor)
{
  teto_ativo_ = ativo;
  teto_       = valor;
}

// ---------------------------------------------------------------------------
// Habilitacao
// ---------------------------------------------------------------------------

void Eixo::habilitar(bool ligado)
{
  if (!ligado)
  {
    /*
     * Desenergizar com o eixo PARADO nao custa a referencia nesta bancada.
     *
     * Antes custava sempre, e o motivo escrito aqui era que solto o eixo pode
     * ser girado com a mao. Verdade em tese, e errado para este mecanismo: o
     * fuso T8 e autotravante, e na posicao de medicao o protetor apoia no
     * prato, nao no anteparo de deslocamento — nao ha forca axial que o
     * faca girar.
     *
     * A regra antiga tinha consequencia pratica grave. O motor energizado
     * perturba a leitura da celula de carga, entao ele precisa ser desligado em
     * toda medicao, calibracao e tara. Invalidando a origem a cada uma delas, o
     * ensaio teria de referenciar entre uma medicao e a seguinte.
     *
     * O que continua custando a referencia e desenergizar EM MOVIMENTO: ai o
     * rotor segue por inercia contra o campo e escorrega passos sem conta. Isso
     * quem marca e abortar(), logo abaixo, e so quando havia movimento.
     */
    if (ocupado()) abortar();

    io_escrever(pin_en_, true);
    habilitado_ = false;
  }
  else
  {
    io_escrever(pin_en_, false);
    habilitado_ = true;
  }
}
