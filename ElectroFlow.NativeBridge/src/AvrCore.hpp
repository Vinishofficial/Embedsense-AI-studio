#pragma once

#include "ElectroFlowBridge.h"
#include <array>
#include <cstdint>
#include <deque>
#include <string>
#include <vector>

namespace electroflow::avr {

class AvrMcu {
public:
    static constexpr uint32_t FLASH_WORDS = 16384; // 32 KB Flash
    static constexpr uint32_t SRAM_SIZE   = 2304;  // 32 regs + 224 I/O + 2048 RAM
    static constexpr size_t   EVENT_CAP   = 4096;

    AvrMcu();

    void reset(bool preserve_flash = true);
    bool load_hex_text(const char* hex_text, std::string& out_error);
    bool load_firmware_file(const char* path, std::string& out_error);

    int32_t step_cycles(uint32_t cycles);

    uint8_t read_port_effective(int32_t port_id) const;
    uint8_t read_ddr(int32_t port_id) const;
    uint8_t read_port_latch(int32_t port_id) const;

    void set_dht11(int pin, int temperature, int humidity);
    void set_environment(int pin, int model, int temperature, int humidity);
    void write_external_pin(int32_t arduino_pin, int32_t level);
    void set_adc_voltage(int32_t adc_channel, double volts);

    int32_t uart_read(uint8_t* out_buf, int32_t max_len);
    int32_t uart_write(const uint8_t* data, int32_t len);

    double get_pin_duty(int32_t arduino_pin) const;
    int32_t poll_pin_events(EfPinEvent* out_events, int32_t max_events);
    uint64_t total_cycles() const { return total_cycles_; }
    const std::string& last_error() const { return last_error_; }

private:
    // Transaction-level Wire adapter used only by the built-in compiler.
    struct Hdc1080 {
        bool powered = false;
        uint16_t temperature = 0, humidity = 0, config = 0x1000;
        uint16_t measured_t = 0, measured_h = 0;
        uint64_t ready = 0;
        uint8_t pointer = 0, address = 0, tx_count = 0, rx_count = 0, index = 0;
        std::array<uint8_t, 3> tx{};
        std::array<uint8_t, 4> rx{};
        uint8_t finish(uint64_t cycle);
        uint8_t request(uint8_t count, uint64_t cycle);
    } hdc_;
    struct Dht11 {
        bool extended = false;
        int port = -1;
        uint8_t mask = 0;
        bool low = false, armed = false;
        uint64_t start = 0, high = 0, response = 0;
        std::array<uint8_t, 5> sample{}, frame{};
        void observe(uint64_t cycle, bool output, bool level);
        bool pulls_low(uint64_t cycle) const;
    };
    std::array<Dht11, 20> sensors_{};
    uint8_t micros_high_ = 0;

    // Core state
    std::array<uint16_t, FLASH_WORDS> flash_{};
    std::array<uint8_t, SRAM_SIZE> mem_{};
    uint32_t pc_{0};
    uint64_t total_cycles_{0};
    bool has_firmware_{false};
    std::string last_error_;

    // External inputs & ADC analog channels
    std::array<uint8_t, 3> ext_pin_level_{};
    std::array<uint8_t, 3> ext_pin_driven_{};
    std::array<double, 8> adc_volts_{};

    // Per-slice PWM/duty & cycle-accurate pin transition log
    std::array<uint32_t, 20> slice_high_cycles_{};
    uint32_t slice_total_cycles_{0};
    std::array<uint8_t, 20> last_observed_pin_level_{};
    std::array<uint8_t, 20> last_observed_pin_dir_{};
    std::vector<EfPinEvent> pin_events_;

    // Timer internal prescaler dividers & 16-bit TEMP latch
    uint32_t prescaler_counter_{0};
    uint8_t timer1_temp_{0};
    int32_t adc_cycles_remaining_{0};

    // USART0 FIFOs
    std::deque<uint8_t> uart_tx_fifo_;
    std::deque<uint8_t> uart_rx_fifo_;

    // Memory / Register helpers
    uint8_t sreg() const { return mem_[0x5F]; }
    void set_sreg(uint8_t v) { mem_[0x5F] = v; }
    uint16_t sp() const { return static_cast<uint16_t>(mem_[0x5D] | (mem_[0x5E] << 8)); }
    void set_sp(uint16_t v) { mem_[0x5D] = static_cast<uint8_t>(v & 0xFF); mem_[0x5E] = static_cast<uint8_t>((v >> 8) & 0xFF); }

    uint16_t reg16(int r) const { return static_cast<uint16_t>(mem_[r] | (mem_[r + 1] << 8)); }
    void set_reg16(int r, uint16_t v) { mem_[r] = static_cast<uint8_t>(v & 0xFF); mem_[r + 1] = static_cast<uint8_t>((v >> 8) & 0xFF); }

    uint8_t read_data(uint16_t addr);
    void write_data(uint16_t addr, uint8_t val);
    uint8_t read_io(uint8_t io_addr) { return read_data(static_cast<uint16_t>(io_addr + 0x20)); }
    void write_io(uint8_t io_addr, uint8_t val) { write_data(static_cast<uint16_t>(io_addr + 0x20), val); }

    void push_u8(uint8_t v);
    uint8_t pop_u8();
    void push_pc(uint32_t ret_pc);
    uint32_t pop_pc();

    int32_t exec_one_instruction();
    void tick_peripherals(uint32_t cycles);
    void tick_timer0(uint32_t old_div, uint32_t new_div);
    void tick_timer1(uint32_t old_div, uint32_t new_div);
    void tick_timer2(uint32_t old_div, uint32_t new_div);
    bool service_interrupts();

    void compute_effective_outputs(std::array<uint8_t, 3>& out_level, std::array<uint8_t, 3>& out_dir) const;
    void sample_pin_transitions(uint64_t cycle_stamp, uint32_t cycles_elapsed);

    // Flag helpers
    void update_flags_add(uint8_t r, uint8_t rd, uint8_t rr);
    void update_flags_sub(uint8_t r, uint8_t rd, uint8_t rr, bool carry_in = false, bool keep_z_if_zero = false);
    void update_flags_logic(uint8_t r);
    void update_flags_shift(uint8_t r, uint8_t c_bit, bool arithmetic);

    static bool is_two_word_opcode(uint16_t op);
    static void map_arduino_pin(int32_t arduino_pin, int& port_id, int& bit);
};

} // namespace electroflow::avr
