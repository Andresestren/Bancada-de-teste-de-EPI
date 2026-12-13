#pragma once

#include <cstdint>

#include "driver/i2c_master.h"

/**
 * @brief Driver minimo para o monitor de energia INA226.
 *
 * Le tensao de shunt e tensao de barramento diretamente dos registradores e
 * calcula corrente e potencia em software. Essa abordagem dispensa o registrador
 * de calibracao do chip, cuja configuracao e fonte comum de erro de escala.
 */
class INA226
{
  public:
    /**
     * @brief Construtor.
     *
     * @param addr    Endereco I2C do dispositivo (0x40 a 0x4F).
     * @param r_shunt Valor do resistor shunt em ohms.
     */
    INA226(uint8_t addr, float r_shunt);

    /**
     * @brief Verifica se o dispositivo responde no barramento.
     *
     * @return Verdadeiro se houve ACK no endereco configurado.
     */
    bool begin(void);

    /**
     * @brief Le a tensao do barramento medido.
     *
     * @return Tensao em volts.
     */
    float read_voltage(void);

    /**
     * @brief Le a corrente atraves do resistor shunt.
     *
     * @return Corrente em amperes (negativa se o sentido for invertido).
     */
    float read_current(void);

  private:
    uint8_t addr;
    float   r_shunt;

    static constexpr uint8_t REG_SHUNT = 0x01;
    static constexpr uint8_t REG_BUS   = 0x02;

    // Resolucao dos registradores, conforme datasheet
    static constexpr float LSB_SHUNT = 2.5e-6f;   // 2,5 uV por bit
    static constexpr float LSB_BUS   = 1.25e-3f;  // 1,25 mV por bit

    /**
     * @brief Le um registrador de 16 bits com sinal.
     *
     * @param reg Endereco do registrador.
     *
     * @return Valor bruto lido.
     */
    i2c_master_dev_handle_t dev = nullptr;

    int16_t read_reg(uint8_t reg);
};
