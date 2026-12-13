#include "tmc2209_uart.hpp"

#include "tempo.hpp"

namespace
{
  constexpr uint8_t SINCRONISMO = 0x05;
  constexpr uint8_t ESCRITA     = 0x80;

  // Posicoes dos campos (datasheet do TMC2209)
  constexpr uint32_t GCONF_EN_SPREADCYCLE   = 1UL << 2;
  constexpr uint32_t GCONF_PDN_DISABLE      = 1UL << 6;
  constexpr uint32_t GCONF_MSTEP_REG_SELECT = 1UL << 7;

  constexpr uint32_t CHOPCONF_TOFF_MASCARA  = 0x0FUL;
  constexpr uint32_t CHOPCONF_VSENSE        = 1UL << 17;
  constexpr uint32_t CHOPCONF_MRES_POS      = 24;
  constexpr uint32_t CHOPCONF_MRES_MASCARA  = 0x0FUL << CHOPCONF_MRES_POS;

  constexpr uint32_t PWMCONF_AUTOSCALE      = 1UL << 18;
  constexpr uint32_t PWMCONF_AUTOGRAD       = 1UL << 19;

  inline uint32_t com_bit(uint32_t reg, uint32_t bit, bool ligado)
  {
    return ligado ? (reg | bit) : (reg & ~bit);
  }
}

bool Tmc2209Uart::begin(uint8_t pino_rx, uint8_t pino_tx)
{
  if (!instalada_)
  {
    uart_config_t cfg = {};
    cfg.baud_rate  = 115200;   // o TMC2209 sincroniza sozinho pelo byte 0x05
    cfg.data_bits  = UART_DATA_8_BITS;
    cfg.parity     = UART_PARITY_DISABLE;
    cfg.stop_bits  = UART_STOP_BITS_1;
    cfg.flow_ctrl  = UART_HW_FLOWCTRL_DISABLE;
    cfg.source_clk = UART_SCLK_DEFAULT;

    // 256 bytes de recepcao, nenhum de transmissao.
    if (uart_driver_install(porta_, 256, 0, 0, nullptr, 0) != ESP_OK) return false;
    if (uart_param_config(porta_, &cfg) != ESP_OK) return false;
    if (uart_set_pin(porta_, pino_tx, pino_rx, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE) != ESP_OK) return false;

    instalada_ = true;
  }

  // Controle pela UART e micropasso pelo registrador
  pdn_disable(true);
  mstep_reg_select(true);

  return true;
}

// ---------------------------------------------------------------------------
// Quadros
// ---------------------------------------------------------------------------

uint8_t Tmc2209Uart::crc8_(const uint8_t *dados, uint8_t tam)
{
  // CRC8, polinomio x^8 + x^2 + x + 1, bits do menos para o mais significativo
  uint8_t crc = 0;

  for (uint8_t i = 0; i < tam; i++)
  {
    uint8_t byte = dados[i];

    for (uint8_t j = 0; j < 8; j++)
    {
      if ((crc >> 7) ^ (byte & 0x01)) crc = (uint8_t)((crc << 1) ^ 0x07);
      else                            crc = (uint8_t)(crc << 1);

      byte >>= 1;
    }
  }

  return crc;
}

void Tmc2209Uart::escrever_(uint8_t reg, uint32_t valor)
{
  if (!instalada_) return;

  uint8_t quadro[8] = {
    SINCRONISMO, endereco_, (uint8_t)(reg | ESCRITA),
    (uint8_t)(valor >> 24), (uint8_t)(valor >> 16), (uint8_t)(valor >> 8), (uint8_t)valor,
    0
  };
  quadro[7] = crc8_(quadro, 7);

  // O chip nao responde a escrita. O eco destes 8 bytes fica no buffer de
  // recepcao e e descartado antes da proxima leitura.
  uart_write_bytes(porta_, quadro, sizeof(quadro));

  espera_ms(ESPERA_RESPOSTA_MS);
}

uint64_t Tmc2209Uart::trocar_quadro_(const uint8_t *pedido, uint8_t tam)
{
  uart_flush_input(porta_);

  uart_write_bytes(porta_, pedido, tam);

  espera_ms(ESPERA_RESPOSTA_MS);

  // Procura o comeco da resposta: 0x05, 0xFF (endereco do mestre) e o
  // registrador pedido. O eco do proprio pedido comeca com 0x05 e o endereco
  // do chip, entao nao casa e e pulado.
  const uint32_t alvo = ((uint32_t)pedido[0] << 16) | 0xFF00 | pedido[2];
  uint32_t       sinc = 0;
  uint32_t       limite = agora_ms() + JANELA_MS;
  uint8_t        byte;

  while (sinc != alvo)
  {
    if ((int32_t)(agora_ms() - limite) >= 0) return 0;
    if (uart_read_bytes(porta_, &byte, 1, 1) != 1) continue;

    sinc = ((sinc << 8) | byte) & 0xFFFFFF;
  }

  uint64_t saida = sinc;
  limite = agora_ms() + JANELA_MS;

  for (uint8_t i = 0; i < 5;)
  {
    if ((int32_t)(agora_ms() - limite) >= 0) return 0;
    if (uart_read_bytes(porta_, &byte, 1, 1) != 1) continue;

    saida = (saida << 8) | byte;
    i++;
  }

  uart_flush_input(porta_);

  return saida;
}

uint32_t Tmc2209Uart::ler_(uint8_t reg)
{
  if (!instalada_)
  {
    CRCerror = true;
    return 0;
  }

  uint8_t pedido[4] = { SINCRONISMO, endereco_, reg, 0 };
  pedido[3] = crc8_(pedido, 3);

  uint64_t saida = 0;

  for (uint8_t tentativa = 0; tentativa < TENTATIVAS; tentativa++)
  {
    saida = trocar_quadro_(pedido, sizeof(pedido));

    espera_ms(ESPERA_RESPOSTA_MS);

    uint8_t resposta[8];
    for (uint8_t k = 0; k < 8; k++) resposta[k] = (uint8_t)(saida >> (56 - 8 * k));

    // Como na TMCStepper: CRC que nao confere, ou que da zero (resposta toda
    // zerada, que e o que sobra quando nada chegou), conta como falha.
    const uint8_t crc = crc8_(resposta, 7);

    CRCerror = false;

    if (crc != (uint8_t)saida || crc == 0)
    {
      CRCerror = true;
      saida = 0;
    }
    else
    {
      break;
    }
  }

  return (uint32_t)(saida >> 8);
}

// ---------------------------------------------------------------------------
// Campos
// ---------------------------------------------------------------------------

void Tmc2209Uart::pdn_disable(bool v)
{
  gconf_ = com_bit(gconf_, GCONF_PDN_DISABLE, v);
  escrever_(REG_GCONF, gconf_);
}

void Tmc2209Uart::mstep_reg_select(bool v)
{
  gconf_ = com_bit(gconf_, GCONF_MSTEP_REG_SELECT, v);
  escrever_(REG_GCONF, gconf_);
}

bool Tmc2209Uart::mstep_reg_select(void)
{
  return (ler_(REG_GCONF) & GCONF_MSTEP_REG_SELECT) != 0;
}

void Tmc2209Uart::en_spreadCycle(bool v)
{
  gconf_ = com_bit(gconf_, GCONF_EN_SPREADCYCLE, v);
  escrever_(REG_GCONF, gconf_);
}

bool Tmc2209Uart::en_spreadCycle(void)
{
  return (ler_(REG_GCONF) & GCONF_EN_SPREADCYCLE) != 0;
}

void Tmc2209Uart::toff(uint8_t v)
{
  chopconf_ = (chopconf_ & ~CHOPCONF_TOFF_MASCARA) | (v & CHOPCONF_TOFF_MASCARA);
  escrever_(REG_CHOPCONF, chopconf_);
}

void Tmc2209Uart::microsteps(uint16_t passos)
{
  uint8_t mres;

  switch (passos)
  {
    case 256: mres = 0; break;
    case 128: mres = 1; break;
    case  64: mres = 2; break;
    case  32: mres = 3; break;
    case  16: mres = 4; break;
    case   8: mres = 5; break;
    case   4: mres = 6; break;
    case   2: mres = 7; break;
    case   0: mres = 8; break;
    default:  return;     // valor invalido: nada e escrito, como na TMCStepper
  }

  chopconf_ = (chopconf_ & ~CHOPCONF_MRES_MASCARA) | ((uint32_t)mres << CHOPCONF_MRES_POS);
  escrever_(REG_CHOPCONF, chopconf_);
}

uint16_t Tmc2209Uart::microsteps(void)
{
  const uint8_t mres = (uint8_t)((ler_(REG_CHOPCONF) & CHOPCONF_MRES_MASCARA) >> CHOPCONF_MRES_POS);

  switch (mres)
  {
    case 0: return 256;
    case 1: return 128;
    case 2: return  64;
    case 3: return  32;
    case 4: return  16;
    case 5: return   8;
    case 6: return   4;
    case 7: return   2;
    default: return  0;
  }
}

void Tmc2209Uart::pwm_autoscale(bool v)
{
  pwmconf_ = com_bit(pwmconf_, PWMCONF_AUTOSCALE, v);
  escrever_(REG_PWMCONF, pwmconf_);
}

void Tmc2209Uart::pwm_autograd(bool v)
{
  pwmconf_ = com_bit(pwmconf_, PWMCONF_AUTOGRAD, v);
  escrever_(REG_PWMCONF, pwmconf_);
}

void Tmc2209Uart::vsense_(bool v)
{
  chopconf_ = com_bit(chopconf_, CHOPCONF_VSENSE, v);
  escrever_(REG_CHOPCONF, chopconf_);
}

void Tmc2209Uart::irun_(uint8_t v)
{
  ihold_irun_ = (ihold_irun_ & ~(0x1FUL << 8)) | ((uint32_t)(v & 0x1F) << 8);
  escrever_(REG_IHOLD_IRUN, ihold_irun_);
}

void Tmc2209Uart::ihold_(uint8_t v)
{
  ihold_irun_ = (ihold_irun_ & ~0x1FUL) | (uint32_t)(v & 0x1F);
  escrever_(REG_IHOLD_IRUN, ihold_irun_);
}

void Tmc2209Uart::rms_current(uint16_t ma)
{
  /*
   * A mesma conta da TMCStepper, ate na ordem das operacoes e no truncamento.
   *
   * CS e a escala de corrente (0 a 31). Com a sensibilidade normal (0,325 V
   * de fundo), correntes baixas dariam CS < 16 e perderiam resolucao; ai liga
   * o vsense (0,180 V) e refaz a conta. A corrente de repouso e metade da de
   * movimento.
   */
  uint8_t cs = (uint8_t)(32.0 * 1.41421 * ma / 1000.0 * (r_sense_ + 0.02) / 0.325 - 1);

  if (cs < 16)
  {
    vsense_(true);
    cs = (uint8_t)(32.0 * 1.41421 * ma / 1000.0 * (r_sense_ + 0.02) / 0.180 - 1);
  }
  else
  {
    vsense_(false);
  }

  if (cs > 31) cs = 31;

  irun_(cs);
  ihold_((uint8_t)(cs * 0.5f));
}

void Tmc2209Uart::SGTHRS(uint8_t v)
{
  escrever_(REG_SGTHRS, v);
}

void Tmc2209Uart::TCOOLTHRS(uint32_t v)
{
  escrever_(REG_TCOOLTHRS, v & 0xFFFFFUL);   // registrador de 20 bits
}

uint16_t Tmc2209Uart::SG_RESULT(void)
{
  return (uint16_t)ler_(REG_SG_RESULT);
}

uint32_t Tmc2209Uart::TSTEP(void)
{
  return ler_(REG_TSTEP);
}

uint8_t Tmc2209Uart::pwm_scale_sum(void)
{
  return (uint8_t)(ler_(REG_PWM_SCALE) & 0xFF);
}

uint32_t Tmc2209Uart::IOIN(void)
{
  return ler_(REG_IOIN);
}

uint8_t Tmc2209Uart::version(void)
{
  return (uint8_t)(ler_(REG_IOIN) >> 24);
}

uint32_t Tmc2209Uart::DRV_STATUS(void)
{
  return ler_(REG_DRV_STATUS);
}
