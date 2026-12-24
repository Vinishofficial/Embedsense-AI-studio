#include "ElectroFlowBridge.h"
#include "AvrCore.hpp"
#include <algorithm>
#include <cstring>

using electroflow::avr::AvrMcu;

extern "C" {

EF_API void* mcu_init(const char* firmware_path) {
    auto* mcu = new AvrMcu();
    if (firmware_path && firmware_path[0] != '\0') {
        std::string err;
        mcu->load_firmware_file(firmware_path, err);
    }
    return mcu;
}

EF_API void mcu_set_environment(void* handle, int32_t pin, int32_t model, int32_t temperature, int32_t humidity) {
    if (handle) static_cast<AvrMcu*>(handle)->set_environment(pin, model, temperature, humidity);
}

EF_API void mcu_set_dht11(void* handle, int32_t pin, int32_t temperature, int32_t humidity) {
    if (handle) static_cast<AvrMcu*>(handle)->set_dht11(pin, temperature, humidity);
}

EF_API void mcu_reset(void* handle) {
    if (!handle) return;
    static_cast<AvrMcu*>(handle)->reset(true);
}

EF_API int32_t mcu_step_cycles(void* handle, uint32_t cycles) {
    if (!handle) return -1;
    return static_cast<AvrMcu*>(handle)->step_cycles(cycles);
}

EF_API uint8_t mcu_read_port(void* handle, int32_t port_id) {
    if (!handle) return 0;
    return static_cast<AvrMcu*>(handle)->read_port_effective(port_id);
}

EF_API void mcu_write_pin(void* handle, int32_t arduino_pin, int32_t level) {
    if (!handle) return;
    static_cast<AvrMcu*>(handle)->write_external_pin(arduino_pin, level);
}

EF_API void mcu_set_adc_voltage(void* handle, int32_t adc_channel, double volts) {
    if (!handle) return;
    static_cast<AvrMcu*>(handle)->set_adc_voltage(adc_channel, volts);
}

EF_API int32_t mcu_uart_read(void* handle, uint8_t* out_buffer, int32_t max_len) {
    if (!handle) return 0;
    return static_cast<AvrMcu*>(handle)->uart_read(out_buffer, max_len);
}

EF_API int32_t mcu_uart_write(void* handle, const uint8_t* data, int32_t len) {
    if (!handle) return 0;
    return static_cast<AvrMcu*>(handle)->uart_write(data, len);
}

EF_API void mcu_dispose(void* handle) {
    delete static_cast<AvrMcu*>(handle);
}

EF_API int32_t mcu_load_firmware(void* handle, const char* firmware_path) {
    if (!handle) return -1;
    std::string err;
    return static_cast<AvrMcu*>(handle)->load_firmware_file(firmware_path, err) ? 0 : -1;
}

EF_API int32_t mcu_load_hex_text(void* handle, const char* intel_hex_text) {
    if (!handle) return -1;
    std::string err;
    return static_cast<AvrMcu*>(handle)->load_hex_text(intel_hex_text, err) ? 0 : -1;
}

EF_API uint8_t mcu_read_ddr(void* handle, int32_t port_id) {
    if (!handle) return 0;
    return static_cast<AvrMcu*>(handle)->read_ddr(port_id);
}

EF_API uint8_t mcu_read_port_latch(void* handle, int32_t port_id) {
    if (!handle) return 0;
    return static_cast<AvrMcu*>(handle)->read_port_latch(port_id);
}

EF_API double mcu_get_pin_duty(void* handle, int32_t arduino_pin) {
    if (!handle) return 0.0;
    return static_cast<AvrMcu*>(handle)->get_pin_duty(arduino_pin);
}

EF_API int32_t mcu_poll_pin_events(void* handle, EfPinEvent* out_events, int32_t max_events) {
    if (!handle) return 0;
    return static_cast<AvrMcu*>(handle)->poll_pin_events(out_events, max_events);
}

EF_API uint64_t mcu_get_total_cycles(void* handle) {
    if (!handle) return 0;
    return static_cast<AvrMcu*>(handle)->total_cycles();
}

EF_API int32_t mcu_get_last_error(void* handle, char* out_buf, int32_t max_len) {
    if (!handle || !out_buf || max_len <= 0) return 0;
    const auto& msg = static_cast<AvrMcu*>(handle)->last_error();
    int32_t n = std::min<int32_t>(static_cast<int32_t>(msg.size()), max_len - 1);
    if (n > 0) std::memcpy(out_buf, msg.data(), static_cast<size_t>(n));
    out_buf[n] = '\0';
    return n;
}

}
