#include "tmc_driver.hpp"

#include "tempo.hpp"

TMCDriver::TMCDriver(uart_port_t porta, uint8_t pin_rx, uint8_t pin_tx, uint8_t pin_diag)
  : pin_rx_(pin_rx),
    pin_tx_(pin_tx),
    pin_diag_(pin_diag),
    tmc_(porta, R_SENSE, ENDERECO)
{
}

bool TMCDriver::begin(void)
{
  io_config_entrada(pin_diag_);

  // 115200 bps é a taxa usual para o TMC2209 e dispensa ajuste do chip, que
  // sincroniza automaticamente pelo byte de sincronismo de cada quadro.
  if (!tmc_.begin(pin_rx_, pin_tx_))
  {
    presente_ = false;
    return false;
  }

  espera_ms(20);

  presente_ = testar_comunicacao();

  if (!presente_) return false;

  reconfigurar();

  set_tcoolthrs(tcoolthrs_);   // nasce em zero, ou seja, desativado

  return true;
}

/*
 * Escrever e conferir, em vez de escrever e confiar.
 *
 * Esta funcao existe por causa de um erro de 100 % na escala do eixo que
 * passou despercebido.
 *
 * O chip nao tem como avisar que uma escrita se perdeu: ele descarta em
 * silencio o quadro cujo CRC nao confere. E numa UART de fio unico, perder
 * quadro acontece. O resultado e o pior tipo de falha que uma bancada de
 * medicao pode ter: o firmware mostra o valor que PEDIU, o chip opera com
 * OUTRO, e nada na tela denuncia a diferenca.
 *
 * Com o microstep isso vira erro de escala direto. Com MS1 e MS2 aterrados o
 * TMC2209 nasce em 1/8; esta bancada precisa de 1/16. Se a escrita de 1/16 se
 * perde, cada passo anda o dobro, e um comando de 5 mm move o anteparo de
 * deslocamento 10 mm — sem erro, sem alarme, sem nada. Toda a conta de passos
 * por milimetro repousa nesta unica escrita ter chegado.
 *
 * Por isso aqui se escreve, se le de volta e se compara, ate cinco vezes. E
 * por isso o resultado sobe na telemetria: a tela precisa poder dizer em qual
 * divisao o chip esta, e nao em qual deveria estar.
 *
 * O mstep_reg_select tem que ir junto e tambem ser conferido. Ele e quem manda
 * o chip obedecer ao registrador em vez dos pinos MS1 e MS2. Com ele em zero,
 * o MRES pode ler 1/16 de volta enquanto o chip divide por 8 segundo os pinos
 * — ou seja, a propria leitura de confirmacao mentiria.
 */
bool TMCDriver::reconfigurar(void)
{
  microstep_ok_ = false;
  microstep_    = 0;

  if (!presente_) return false;

  for (uint8_t tentativa = 1; tentativa <= TENTATIVAS_CONFIG; tentativa++)
  {
    tentativas_config_ = tentativa;

    tmc_.toff(5);                 // habilita o estagio de saida
    tmc_.pdn_disable(true);       // controle pela UART, nao pelo pino PDN
    tmc_.mstep_reg_select(true);  // MRES manda, nao os pinos MS1/MS2
    tmc_.rms_current(corrente_ma_);
    tmc_.microsteps(MICROSTEP_ALVO);

    // StealthChop2 com ajuste automatico, que e o que o pino SPREAD aterrado
    // ja seleciona. Repetir por UART apenas torna a configuracao explicita — e
    // vale notar que e o modo certo: o StallGuard4 do TMC2209 foi projetado
    // para o StealthChop, ao contrario do StallGuard2 das geracoes anteriores,
    // que exigia SpreadCycle.
    tmc_.en_spreadCycle(false);
    tmc_.pwm_autoscale(true);
    tmc_.pwm_autograd(true);
    tmc_.SGTHRS(sgthrs_);

    espera_ms(20);

    // Leitura de volta. Cada getter e um quadro na UART, entao o CRC de cada
    // um precisa ser olhado logo depois dele — um quadro ruim devolve zero, e
    // zero aqui passaria por "divisao desconhecida" em vez de erro de leitura.
    const uint16_t ms       = tmc_.microsteps();
    const bool     ms_ruim  = tmc_.CRCerror;
    const bool     spread   = tmc_.en_spreadCycle();
    const bool     sc_ruim  = tmc_.CRCerror;
    const bool     reg_sel  = tmc_.mstep_reg_select();
    const bool     rs_ruim  = tmc_.CRCerror;

    if (ms_ruim || sc_ruim || rs_ruim)
    {
      erros_leitura_++;
      espera_ms(30);
      continue;
    }

    microstep_ = ms;

    if (ms == MICROSTEP_ALVO && reg_sel && !spread)
    {
      microstep_ok_ = true;
      return true;
    }

    espera_ms(30);
  }

  return false;
}

uint16_t TMCDriver::sg_result(void)
{
  if (!presente_) return ultimo_sg_;

  const uint16_t valor = tmc_.SG_RESULT();

  // A biblioteca devolve zero quando o quadro de resposta nao passa na
  // verificacao, e esse zero chega aqui igual a uma carga real de zero. Sem
  // esta checagem a leitura cai a zero e volta sozinha na tela, o que nao e o
  // StallGuard medindo coisa alguma — e um quadro perdido no caminho.
  if (tmc_.CRCerror)
  {
    erros_leitura_++;
    return ultimo_sg_;
  }

  ultimo_sg_ = valor;

  return valor;
}

void TMCDriver::set_sgthrs(uint8_t valor)
{
  sgthrs_ = valor;

  if (presente_) tmc_.SGTHRS(valor);
}

void TMCDriver::set_tcoolthrs(uint32_t valor)
{
  tcoolthrs_ = valor;

  if (presente_) tmc_.TCOOLTHRS(valor);
}

uint8_t TMCDriver::pwm_escala(void)
{
  if (!presente_) return ultima_pwm_;

  const uint8_t valor = tmc_.pwm_scale_sum();

  // Mesmo cuidado das demais leituras: a biblioteca devolve zero no quadro
  // corrompido, e aqui um zero falso seria lido como autoescala estavel —
  // justamente a conclusao oposta da verdadeira.
  if (tmc_.CRCerror)
  {
    erros_leitura_++;
    return ultima_pwm_;
  }

  ultima_pwm_ = valor;

  return valor;
}

uint32_t TMCDriver::tstep(void)
{
  if (!presente_) return ultimo_tstep_;

  const uint32_t valor = tmc_.TSTEP();

  if (tmc_.CRCerror)
  {
    erros_leitura_++;
    return ultimo_tstep_;
  }

  ultimo_tstep_ = valor;

  return valor;
}

bool TMCDriver::testar_comunicacao(void)
{
  // O teste é feito sobre IOIN, e não sobre o test_connection() da biblioteca.
  // Aquele examina DRV_STATUS, que depende do estágio de saída estar ativo:
  // chamado antes de toff() ser escrito, pode devolver tudo zero num chip
  // perfeitamente vivo e produzir um falso negativo.
  //
  // IOIN não tem esse problema. É um registrador de leitura que carrega o
  // nível dos pinos de controle nos bits baixos e a versão do silício nos
  // altos, e responde independentemente da configuração. O que se procura são
  // os dois modos de falha do barramento de fio único:
  //
  //   0x00000000  linha presa ao terra, ou chip mudo
  //   0xFFFFFFFF  linha flutuando, puxada pelo pull-up
  //
  // Qualquer outro valor só pode ter vindo do chip. Note que o critério não é
  // a versão valer um número específico: comparar com 0x21 faria o driver ser
  // dado como ausente se a Trinamic mudasse a revisão do silício.
  const uint32_t ioin = tmc_.IOIN();

  presente_ = (ioin != 0x00000000UL) && (ioin != 0xFFFFFFFFUL);
  versao_   = presente_ ? tmc_.version() : 0;

  return presente_;
}

void TMCDriver::set_corrente(uint16_t ma)
{
  // O divisor analógico de VREF impõe o teto; a UART só reduz a partir dele.
  if (ma > CORRENTE_MAXIMA_MA) ma = CORRENTE_MAXIMA_MA;
  if (ma == 0)                 ma = CORRENTE_PADRAO_MA;

  corrente_ma_ = ma;

  if (presente_) tmc_.rms_current(ma);
}

uint16_t TMCDriver::set_corrente_referencia(uint16_t ma)
{
  if (ma > CORRENTE_MAXIMA_MA) ma = CORRENTE_MAXIMA_MA;
  if (ma == 0)                 ma = CORRENTE_REFERENCIA_MA;

  corrente_ref_ma_ = ma;

  // Nao aplica agora: so vale durante o referenciamento, e aplica-la aqui
  // mudaria o torque do movimento em curso sem ninguem ter pedido.
  return corrente_ref_ma_;
}

void TMCDriver::ler_falhas(bool &sobretemperatura, bool &curto)
{
  sobretemperatura = curto = false;

  if (!presente_) return;

  const uint32_t status = tmc_.DRV_STATUS();

  /*
   * Uma leitura so, e conferida.
   *
   * Antes eram oito chamadas separadas — otpw(), ot(), s2ga(), s2gb() e as
   * demais —, cada uma um quadro na UART de fio unico. Oito chances de o quadro
   * se corromper, e nenhuma conferencia de CRC: a biblioteca devolve zero no
   * quadro ruim, e um bit de falha lido de lixo vira alarme sem nada ter
   * acontecido.
   */
  if (tmc_.CRCerror)
  {
    erros_leitura_++;
    return;
  }

  // Posicoes dos bits no DRV_STATUS do TMC2209
  sobretemperatura = (status & (1UL << 0))    // ot
                  || (status & (1UL << 1));   // otpw

  curto = (status & (1UL << 2))    // s2vsa
       || (status & (1UL << 3))    // s2vsb
       || (status & (1UL << 27))   // s2ga
       || (status & (1UL << 28));  // s2gb

  /*
   * Bobina aberta (bits 29 e 30, ola e olb) nao e lida, de proposito.
   *
   * O TMC2209 detecta bobina aberta comparando corrente esperada com corrente
   * real, e isso so tem significado com o motor em movimento e sob corrente
   * plena. Parado, os bits acusam falso quase sempre. Em StealthChop acusam
   * falso tambem girando devagar — e StealthChop e obrigatorio aqui, porque o
   * StallGuard4 so existe nesse modo.
   *
   * Primeiro saiu do aviso de desvio; depois, da tela de diagnostico tambem,
   * onde aparecia "acusou bobina aberta" quase o tempo todo com o motor
   * funcionando normalmente. Um indicador que esta sempre errado nao e
   * informacao. Uma bobina aberta de verdade aparece de outro jeito: o eixo
   * nao anda e o referenciamento nao acha o batente.
   */
}
