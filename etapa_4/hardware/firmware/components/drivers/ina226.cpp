#include "ina226.hpp"

#include "barramento_i2c.hpp"

INA226::INA226(uint8_t addr, float r_shunt)
  : addr(addr), r_shunt(r_shunt)
{
}

bool INA226::begin(void)
{
  // O dispositivo e registrado mesmo que nao responda agora: as leituras
  // seguem sendo tentadas e devolvem zero se falharem.
  dev = barramento_i2c::dispositivo(addr);

  return barramento_i2c::responde(addr);
}

int16_t INA226::read_reg(uint8_t reg)
{
  if (dev == nullptr) return 0;

  // Escreve o ponteiro do registrador e le os dois bytes com reinicio (repeated
  // start), sem soltar o barramento no meio, como o endTransmission(false).
  uint8_t dados[2] = { 0, 0 };

  if (i2c_master_transmit_receive(dev, &reg, 1, dados, sizeof(dados), barramento_i2c::PRAZO_MS) != ESP_OK)
  {
    return 0;
  }

  const uint16_t raw = ((uint16_t)dados[0] << 8) | dados[1];

  return (int16_t)raw;
}

float INA226::read_voltage(void)
{
  // O registrador de tensao de barramento e sempre positivo
  return (float)((uint16_t)read_reg(REG_BUS)) * LSB_BUS;
}

float INA226::read_current(void)
{
  float v_shunt = (float)read_reg(REG_SHUNT) * LSB_SHUNT;

  return v_shunt / r_shunt;
}
