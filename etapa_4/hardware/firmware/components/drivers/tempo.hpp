#pragma once

/**
 * @file tempo.hpp
 * @brief Relogio e esperas, sobre o ESP-IDF.
 *
 * agora_ms() e o tempo desde a partida, tirado do esp_timer. espera_ms() cede
 * a CPU com vTaskDelay(); espera_us() e espera ativa, para pulsos curtos.
 */

#include <cstdint>

#include "esp_rom_sys.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"

/// Milissegundos desde a partida. Da a volta em ~49 dias;
/// por isso toda comparacao de prazo e feita pela diferenca, nunca pelo valor.
static inline uint32_t agora_ms(void)
{
  return (uint32_t)(esp_timer_get_time() / 1000ULL);
}

/// Espera cedendo a CPU. Com o FreeRTOS a 1000 Hz, 1 tique = 1 ms.
static inline void espera_ms(uint32_t ms)
{
  vTaskDelay(pdMS_TO_TICKS(ms));
}

/// Espera ativa, sem ceder a CPU. So para temporizar pulsos curtos.
static inline void espera_us(uint32_t us)
{
  esp_rom_delay_us(us);
}
