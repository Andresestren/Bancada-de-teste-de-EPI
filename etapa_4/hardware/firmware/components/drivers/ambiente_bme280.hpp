#pragma once

/**
 * @file ambiente_bme280.hpp
 * @brief Temperatura, umidade e pressao do BME280, com a API oficial da Bosch.
 *
 * A medicao e as formulas de compensacao sao as da propria Bosch (componente
 * bme280, copiado sem alteracao); aqui ficam so a ponte com o I2C do ESP-IDF
 * e a configuracao: modo normal, sobreamostragem x16 nos tres canais, filtro
 * desligado, espera de 0,5 ms entre medidas.
 */

#include <cstdint>

#include "bme280.h"
#include "driver/i2c_master.h"

class AmbienteBme280
{
  public:
    bool begin(uint8_t endereco);

    /**
     * @brief Le os tres valores numa transacao so.
     *
     * @return falso se o sensor nao respondeu; os valores saem NAN.
     */
    bool ler(float &temperatura_c, float &umidade_pct, float &pressao_pa);

    bool presente(void) const { return presente_; }

  private:
    static BME280_INTF_RET_TYPE ler_registros_(uint8_t reg, uint8_t *dados, uint32_t n, void *ctx);
    static BME280_INTF_RET_TYPE escrever_registros_(uint8_t reg, const uint8_t *dados, uint32_t n, void *ctx);
    static void esperar_us_(uint32_t us, void *ctx);

    struct bme280_dev       dev_ = {};
    i2c_master_dev_handle_t i2c_ = nullptr;
    bool                    presente_ = false;
};
