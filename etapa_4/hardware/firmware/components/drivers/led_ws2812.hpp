#pragma once

/**
 * @file led_ws2812.hpp
 * @brief O LED indicador WS2812D, sobre o periferico RMT do ESP-IDF.
 *
 * Para um LED so, o driver RMT do proprio ESP-IDF resolve em poucas linhas —
 * e o mesmo mecanismo que o componente oficial led_strip da Espressif usa por
 * baixo, sem trazer uma dependencia.
 *
 * Tempos de bit a 800 kHz: 0 = 400 ns alto + 850 ns baixo; 1 = 800 ns alto +
 * 450 ns baixo. A ordem dos bytes e R, G, B, a deste LED.
 */

#include <cstdint>

#include "driver/rmt_encoder.h"
#include "driver/rmt_tx.h"

class LedWs2812
{
  public:
    explicit LedWs2812(uint8_t pino) : pino_(pino) {}

    bool begin(void);

    /// Acende com a cor pedida (0 a 255 por canal). Bloqueia ~40 us.
    void cor(uint8_t r, uint8_t g, uint8_t b);

  private:
    const uint8_t        pino_;
    rmt_channel_handle_t canal_       = nullptr;
    rmt_encoder_handle_t codificador_ = nullptr;
};
