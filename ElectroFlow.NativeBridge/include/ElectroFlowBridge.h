#pragma once

#include <cstdint>

#ifdef _WIN32
#  ifdef ELECTROFLOW_NATIVE_EXPORTS
#    define EF_API __declspec(dllexport)
#  else
#    define EF_API __declspec(dllimport)
#  endif
#else
#  define EF_API
#endif

extern "C" {

// Port IDs matching ATmega328P register banks: 0=PORTB (D8..D13), 1=PORTC (A0..A5), 2=PORTD (D0..D7)
enum EfPortId : int32_t {
    EF_PORT_B = 0,
    EF_PORT_C = 1,
    EF_PORT_D = 2
};

// Pin transition event captured at single-cycle resolution during mcu_step_cycles
struct EfPinEvent {
    uint64_t cycleOffset;
    uint8_t arduinoPin; // 0..19 (D0..D13, A0..A5)
    uint8_t level;      // 0 or 1
    uint8_t isOutput;   // 1 if DDR bit is output
    uint8_t reserved;
};

EF_API void* mcu_init(const char* firmware_path);
EF_API void mcu_set_environment(void* handle, int32_t pin, int32_t model, int32_t temperature, int32_t humidity);
EF_API void mcu_set_dht11(void* handle, int32_t pin, int32_t temperature, int32_t humidity);
EF_API void mcu_reset(void* handle);
EF_API int32_t mcu_step_cycles(void* handle, uint32_t cycles);
EF_API uint8_t mcu_read_port(void* handle, int32_t port_id);
EF_API void mcu_write_pin(void* handle, int32_t arduino_pin, int32_t level);
EF_API void mcu_set_adc_voltage(void* handle, int32_t adc_channel, double volts);
EF_API int32_t mcu_uart_read(void* handle, uint8_t* out_buffer, int32_t max_len);
EF_API int32_t mcu_uart_write(void* handle, const uint8_t* data, int32_t len);
EF_API void mcu_dispose(void* handle);

// Supplementary helpers for firmware upload, pin direction/PWM metrics, and sub-slice events
EF_API int32_t mcu_load_firmware(void* handle, const char* firmware_path);
EF_API int32_t mcu_load_hex_text(void* handle, const char* intel_hex_text);
EF_API uint8_t mcu_read_ddr(void* handle, int32_t port_id);
EF_API uint8_t mcu_read_port_latch(void* handle, int32_t port_id);
EF_API double mcu_get_pin_duty(void* handle, int32_t arduino_pin);
EF_API int32_t mcu_poll_pin_events(void* handle, EfPinEvent* out_events, int32_t max_events);
EF_API uint64_t mcu_get_total_cycles(void* handle);
EF_API int32_t mcu_get_last_error(void* handle, char* out_buf, int32_t max_len);

}
