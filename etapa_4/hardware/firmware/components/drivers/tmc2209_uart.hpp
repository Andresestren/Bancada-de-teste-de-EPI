#pragma once

/**
 * @file tmc2209_uart.hpp
 * @brief Registradores do TMC2209 pela UART de fio unico, sobre o driver de
 *        UART do ESP-IDF.
 *
 * Nao ha componente ESP-IDF pronto e confiavel para o TMC2209, entao esta
 * classe foi escrita a partir do datasheet, com a biblioteca TMCStepper 0.7.3
 * como referencia, e desenvolvida com auxilio de IA (Claude, da Anthropic).
 * Ela segue o datasheet e o que a TMCStepper faz:
 *
 *   - o quadro: sincronismo 0x05, endereco, registrador, dados, CRC8;
 *   - os tempos: 2 ms de espera de resposta, 5 ms de janela, 2 tentativas;
 *   - o descarte do eco (TX e RX estao ligados no mesmo no);
 *   - os registradores-sombra, com os mesmos valores iniciais da TMCStepper.
 *     Isso importa: escrever um campo reescreve o registrador inteiro, e os
 *     outros campos saem da sombra. Valores iniciais diferentes mudariam a
 *     configuracao do chip sem ninguem ter pedido.
 *
 * Os nomes dos metodos sao os dos registradores e campos do datasheet, os
 * mesmos da TMCStepper, para o TMCDriver continuar legivel.
 *
 * Conferido fora da placa: para correntes de 50 a 1170 mA, a sequencia de
 * configuracao gera os mesmos bytes na UART que a TMCStepper geraria.
 *
 * Referencia: TMCStepper, MIT License, Copyright (c) 2019 teemuatlut.
 */

#include <cstdint>

#include "driver/uart.h"

class Tmc2209Uart
{
  public:
    Tmc2209Uart(uart_port_t porta, float r_sense, uint8_t endereco)
      : porta_(porta), r_sense_(r_sense), endereco_(endereco) {}

    /// Instala a UART (115200 8N1) e passa o controle ao registrador:
    /// pdn_disable e mstep_reg_select, como o begin() da TMCStepper.
    bool begin(uint8_t pino_rx, uint8_t pino_tx);

    /// Verdadeiro se a ultima leitura falhou (CRC ruim ou sem resposta).
    bool CRCerror = false;

    // --- GCONF -----------------------------------------------------------------
    void pdn_disable(bool v);
    void mstep_reg_select(bool v);
    bool mstep_reg_select(void);
    void en_spreadCycle(bool v);
    bool en_spreadCycle(void);

    // --- CHOPCONF --------------------------------------------------------------
    void     toff(uint8_t v);
    void     microsteps(uint16_t passos);
    uint16_t microsteps(void);

    // --- PWMCONF ---------------------------------------------------------------
    void pwm_autoscale(bool v);
    void pwm_autograd(bool v);

    // --- Corrente (IHOLD_IRUN + vsense), mesma conta da TMCStepper ---------------
    void rms_current(uint16_t ma);

    // --- Registradores avulsos -----------------------------------------------------
    void     SGTHRS(uint8_t v);
    void     TCOOLTHRS(uint32_t v);
    uint16_t SG_RESULT(void);
    uint32_t TSTEP(void);
    uint8_t  pwm_scale_sum(void);
    uint32_t IOIN(void);
    uint8_t  version(void);
    uint32_t DRV_STATUS(void);

  private:
    // Enderecos dos registradores (datasheet do TMC2209, secao 5)
    static constexpr uint8_t REG_GCONF      = 0x00;
    static constexpr uint8_t REG_IOIN       = 0x06;
    static constexpr uint8_t REG_IHOLD_IRUN = 0x10;
    static constexpr uint8_t REG_TSTEP      = 0x12;
    static constexpr uint8_t REG_TCOOLTHRS  = 0x14;
    static constexpr uint8_t REG_SGTHRS     = 0x40;
    static constexpr uint8_t REG_SG_RESULT  = 0x41;
    static constexpr uint8_t REG_CHOPCONF   = 0x6C;
    static constexpr uint8_t REG_DRV_STATUS = 0x6F;
    static constexpr uint8_t REG_PWMCONF    = 0x70;
    static constexpr uint8_t REG_PWM_SCALE  = 0x71;

    // Tempos e tentativas da TMCStepper
    static constexpr uint32_t ESPERA_RESPOSTA_MS = 2;
    static constexpr uint32_t JANELA_MS          = 5;
    static constexpr uint8_t  TENTATIVAS         = 2;

    void     escrever_(uint8_t reg, uint32_t valor);
    uint32_t ler_(uint8_t reg);
    uint64_t trocar_quadro_(const uint8_t *pedido, uint8_t tam);
    static uint8_t crc8_(const uint8_t *dados, uint8_t tam);

    void vsense_(bool v);
    void irun_(uint8_t v);
    void ihold_(uint8_t v);

    const uart_port_t porta_;
    const float       r_sense_;
    const uint8_t     endereco_;
    bool              instalada_ = false;

    // Sombras com os valores iniciais da TMCStepper (TMC2208Stepper::defaults)
    uint32_t gconf_      = 0x00000101;  // i_scale_analog = 1, multistep_filt = 1
    uint32_t ihold_irun_ = 0x00010000;  // iholddelay = 1
    uint32_t chopconf_   = 0x10000053;  // valor de fabrica do datasheet
    uint32_t pwmconf_    = 0xC10D0024;  // valor de fabrica do datasheet
};
