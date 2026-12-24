#include "AvrCore.hpp"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <fstream>
#include <sstream>

namespace electroflow::avr {

namespace {

// Standard I/O register addresses (data space = io_addr + 0x20)
constexpr uint16_t REG_PINB   = 0x23;
constexpr uint16_t REG_DDRB   = 0x24;
constexpr uint16_t REG_PORTB  = 0x25;
constexpr uint16_t REG_PINC   = 0x26;
constexpr uint16_t REG_DDRC   = 0x27;
constexpr uint16_t REG_PORTC  = 0x28;
constexpr uint16_t REG_PIND   = 0x29;
constexpr uint16_t REG_DDRD   = 0x2A;
constexpr uint16_t REG_PORTD  = 0x2B;

constexpr uint16_t REG_TIFR0  = 0x35;
constexpr uint16_t REG_TIFR1  = 0x36;
constexpr uint16_t REG_TIFR2  = 0x37;

constexpr uint16_t REG_TCCR0A = 0x44;
constexpr uint16_t REG_TCCR0B = 0x45;
constexpr uint16_t REG_TCNT0  = 0x46;
constexpr uint16_t REG_OCR0A  = 0x47;
constexpr uint16_t REG_OCR0B  = 0x48;

constexpr uint16_t REG_SPL    = 0x5D;
constexpr uint16_t REG_SPH    = 0x5E;
constexpr uint16_t REG_SREG   = 0x5F;

constexpr uint16_t REG_TIMSK0 = 0x6E;
constexpr uint16_t REG_TIMSK1 = 0x6F;
constexpr uint16_t REG_TIMSK2 = 0x70;

constexpr uint16_t REG_ADCL   = 0x78;
constexpr uint16_t REG_ADCH   = 0x79;
constexpr uint16_t REG_ADCSRA = 0x7A;
constexpr uint16_t REG_ADCSRB = 0x7B;
constexpr uint16_t REG_ADMUX  = 0x7C;

constexpr uint16_t REG_TCCR1A = 0x80;
constexpr uint16_t REG_TCCR1B = 0x81;
constexpr uint16_t REG_TCCR1C = 0x82;
constexpr uint16_t REG_TCNT1L = 0x84;
constexpr uint16_t REG_TCNT1H = 0x85;
constexpr uint16_t REG_ICR1L  = 0x86;
constexpr uint16_t REG_ICR1H  = 0x87;
constexpr uint16_t REG_OCR1AL = 0x88;
constexpr uint16_t REG_OCR1AH = 0x89;
constexpr uint16_t REG_OCR1BL = 0x8A;
constexpr uint16_t REG_OCR1BH = 0x8B;

constexpr uint16_t REG_TCCR2A = 0xB0;
constexpr uint16_t REG_TCCR2B = 0xB1;
constexpr uint16_t REG_TCNT2  = 0xB2;
constexpr uint16_t REG_OCR2A  = 0xB3;
constexpr uint16_t REG_OCR2B  = 0xB4;

constexpr uint16_t REG_UCSR0A = 0xC0;
constexpr uint16_t REG_UCSR0B = 0xC1;
constexpr uint16_t REG_UCSR0C = 0xC2;
constexpr uint16_t REG_UBRR0L = 0xC4;
constexpr uint16_t REG_UBRR0H = 0xC5;
constexpr uint16_t REG_UDR0   = 0xC6;

constexpr uint8_t SREG_C = 0x01;
constexpr uint8_t SREG_Z = 0x02;
constexpr uint8_t SREG_N = 0x04;
constexpr uint8_t SREG_V = 0x08;
constexpr uint8_t SREG_S = 0x10;
constexpr uint8_t SREG_H = 0x20;
constexpr uint8_t SREG_T = 0x40;
constexpr uint8_t SREG_I = 0x80;

int hex_nibble(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    return -1;
}

int hex_byte(const char* p) {
    int hi = hex_nibble(p[0]);
    int lo = hex_nibble(p[1]);
    if (hi < 0 || lo < 0) return -1;
    return (hi << 4) | lo;
}

template <typename T>
T read_le(const uint8_t* p) {
    T val{};
    std::memcpy(&val, p, sizeof(T));
    return val;
}

} // namespace

AvrMcu::AvrMcu() {
    flash_.fill(0xFFFF);
    reset(false);
}

void AvrMcu::reset(bool preserve_flash) {
    if (!preserve_flash) {
        flash_.fill(0xFFFF);
        has_firmware_ = false;
    }
    mem_.fill(0);
    set_sp(0x08FF);
    mem_[REG_UCSR0A] = 0x20; // UDRE0 ready
    mem_[REG_UCSR0C] = 0x06; // 8N1
    pc_ = 0;
    total_cycles_ = 0;
    sensors_.fill(Dht11{});
    hdc_ = {};
    prescaler_counter_ = 0;
    timer1_temp_ = 0;
    adc_cycles_remaining_ = 0;
    uart_tx_fifo_.clear();
    uart_rx_fifo_.clear();
    slice_high_cycles_.fill(0);
    slice_total_cycles_ = 0;
    last_observed_pin_level_.fill(0);
    last_observed_pin_dir_.fill(0);
    pin_events_.clear();
}

bool AvrMcu::load_hex_text(const char* hex_text, std::string& out_error) {
    if (!hex_text || hex_text[0] == '\0') {
        out_error = "Empty Intel HEX input.";
        last_error_ = out_error;
        return false;
    }

    flash_.fill(0xFFFF);
    std::array<uint8_t, FLASH_WORDS * 2> byte_buf{};
    byte_buf.fill(0xFF);

    uint32_t upper_addr = 0;
    bool saw_data = false;

    std::istringstream stream(hex_text);
    std::string line;
    int line_num = 0;

    while (std::getline(stream, line)) {
        ++line_num;
        while (!line.empty() && (line.back() == '\r' || line.back() == ' ' || line.back() == '\t'))
            line.pop_back();
        if (line.empty()) continue;

        size_t colon = line.find(':');
        if (colon == std::string::npos) continue;
        const char* p = line.c_str() + colon + 1;
        size_t rem = line.size() - colon - 1;
        if (rem < 10) {
            out_error = "Malformed Intel HEX record at line " + std::to_string(line_num);
            last_error_ = out_error;
            return false;
        }

        int count = hex_byte(p);
        int ah = hex_byte(p + 2);
        int al = hex_byte(p + 4);
        int rtype = hex_byte(p + 6);
        if (count < 0 || ah < 0 || al < 0 || rtype < 0 || rem < static_cast<size_t>(10 + count * 2)) {
            out_error = "Invalid Intel HEX field at line " + std::to_string(line_num);
            last_error_ = out_error;
            return false;
        }

        uint8_t checksum = static_cast<uint8_t>(count + ah + al + rtype);
        std::vector<uint8_t> bytes(count);
        for (int i = 0; i < count; ++i) {
            int b = hex_byte(p + 8 + i * 2);
            if (b < 0) {
                out_error = "Invalid HEX byte at line " + std::to_string(line_num);
                last_error_ = out_error;
                return false;
            }
            bytes[i] = static_cast<uint8_t>(b);
            checksum = static_cast<uint8_t>(checksum + b);
        }
        int csum_byte = hex_byte(p + 8 + count * 2);
        if (csum_byte < 0 || static_cast<uint8_t>(checksum + csum_byte) != 0) {
            out_error = "Intel HEX checksum mismatch at line " + std::to_string(line_num);
            last_error_ = out_error;
            return false;
        }

        uint32_t addr16 = static_cast<uint32_t>((ah << 8) | al);
        if (rtype == 0x00) {
            uint32_t base = upper_addr + addr16;
            for (int i = 0; i < count; ++i) {
                uint32_t a = base + static_cast<uint32_t>(i);
                if (a < byte_buf.size()) {
                    byte_buf[a] = bytes[i];
                    saw_data = true;
                }
            }
        } else if (rtype == 0x01) {
            break;
        } else if (rtype == 0x02 && count == 2) {
            upper_addr = static_cast<uint32_t>((bytes[0] << 8) | bytes[1]) << 4;
        } else if (rtype == 0x04 && count == 2) {
            upper_addr = static_cast<uint32_t>((bytes[0] << 8) | bytes[1]) << 16;
        }
    }

    if (!saw_data) {
        out_error = "Intel HEX contained no program bytes.";
        last_error_ = out_error;
        return false;
    }

    for (uint32_t w = 0; w < FLASH_WORDS; ++w) {
        flash_[w] = static_cast<uint16_t>(byte_buf[w * 2] | (byte_buf[w * 2 + 1] << 8));
    }
    has_firmware_ = true;
    reset(true);
    last_error_.clear();
    return true;
}

bool AvrMcu::load_firmware_file(const char* path, std::string& out_error) {
    if (!path || path[0] == '\0') {
        out_error = "Null firmware file path.";
        last_error_ = out_error;
        return false;
    }

    std::ifstream ifs(path, std::ios::binary);
    if (!ifs) {
        out_error = std::string("Cannot open firmware file: ") + path;
        last_error_ = out_error;
        return false;
    }

    std::vector<uint8_t> raw((std::istreambuf_iterator<char>(ifs)), std::istreambuf_iterator<char>());
    if (raw.size() >= 4 && raw[0] == 0x7F && raw[1] == 'E' && raw[2] == 'L' && raw[3] == 'F') {
        // Parse ELF32 little-endian AVR binary
        if (raw.size() < 52 || raw[4] != 1 || raw[5] != 1) {
            out_error = "Unsupported ELF format (expected 32-bit little-endian ELF).";
            last_error_ = out_error;
            return false;
        }
        uint16_t e_machine = read_le<uint16_t>(&raw[18]);
        if (e_machine != 83) {
            out_error = "ELF e_machine is not AVR (83).";
            last_error_ = out_error;
            return false;
        }
        uint32_t e_phoff = read_le<uint32_t>(&raw[28]);
        uint16_t e_phentsize = read_le<uint16_t>(&raw[42]);
        uint16_t e_phnum = read_le<uint16_t>(&raw[44]);

        std::array<uint8_t, FLASH_WORDS * 2> byte_buf{};
        byte_buf.fill(0xFF);
        bool loaded_any = false;

        for (uint16_t i = 0; i < e_phnum; ++i) {
            size_t off = static_cast<size_t>(e_phoff) + static_cast<size_t>(i) * e_phentsize;
            if (off + 32 > raw.size()) break;
            uint32_t p_type   = read_le<uint32_t>(&raw[off + 0]);
            uint32_t p_offset = read_le<uint32_t>(&raw[off + 4]);
            uint32_t p_paddr  = read_le<uint32_t>(&raw[off + 12]);
            uint32_t p_filesz = read_le<uint32_t>(&raw[off + 16]);
            if (p_type == 1 && p_filesz > 0 && p_paddr < byte_buf.size()) {
                for (uint32_t j = 0; j < p_filesz && (p_offset + j) < raw.size(); ++j) {
                    uint32_t dst = p_paddr + j;
                    if (dst < byte_buf.size()) {
                        byte_buf[dst] = raw[p_offset + j];
                        loaded_any = true;
                    }
                }
            }
        }

        if (!loaded_any) {
            out_error = "ELF file contained no loadable flash segments.";
            last_error_ = out_error;
            return false;
        }
        for (uint32_t w = 0; w < FLASH_WORDS; ++w) {
            flash_[w] = static_cast<uint16_t>(byte_buf[w * 2] | (byte_buf[w * 2 + 1] << 8));
        }
        has_firmware_ = true;
        reset(true);
        last_error_.clear();
        return true;
    }

    std::string text(raw.begin(), raw.end());
    return load_hex_text(text.c_str(), out_error);
}

void AvrMcu::map_arduino_pin(int32_t arduino_pin, int& port_id, int& bit) {
    if (arduino_pin >= 0 && arduino_pin <= 7) {
        port_id = EF_PORT_D;
        bit = arduino_pin;
    } else if (arduino_pin >= 8 && arduino_pin <= 13) {
        port_id = EF_PORT_B;
        bit = arduino_pin - 8;
    } else if (arduino_pin >= 14 && arduino_pin <= 19) {
        port_id = EF_PORT_C;
        bit = arduino_pin - 14;
    } else {
        port_id = -1;
        bit = -1;
    }
}

void AvrMcu::set_dht11(int pin, int temperature, int humidity) {
    if (pin < 0 || pin >= 20) return;
    auto& sensor = sensors_[pin];
    if (temperature < 0) { sensor = {}; return; }
    int bit;
    map_arduino_pin(pin, sensor.port, bit);
    sensor.mask = static_cast<uint8_t>(1u << bit);
    sensor.extended = false;
    sensor.sample = {static_cast<uint8_t>(humidity), 0, static_cast<uint8_t>(temperature), 0,
                    static_cast<uint8_t>(temperature + humidity)};
}

// Temperatures and relative humidity arrive in tenths. Pin -1 selects A4/A5.
void AvrMcu::set_environment(int pin, int model, int temperature, int humidity) {
    if (pin == -1) {
        if (model != 1080) { hdc_ = {}; return; }
        hdc_.powered = true;
        hdc_.temperature = static_cast<uint16_t>(std::clamp((temperature + 400) * 16384 / 1650, 0, 16383) * 4);
        hdc_.humidity = static_cast<uint16_t>(std::clamp(humidity * 16384 / 1000, 0, 16383) * 4);
        return;
    }
    if (pin < 0 || pin >= 20) return;
    if (model == 0) { sensors_[pin] = {}; return; }
    if (model == 11) { set_dht11(pin, temperature / 10, humidity / 10); return; }
    auto& sensor = sensors_[pin];
    int bit;
    map_arduino_pin(pin, sensor.port, bit);
    sensor.mask = static_cast<uint8_t>(1u << bit);
    sensor.extended = true;
    const int t = temperature < 0 ? 0x8000 | (-temperature) : temperature;
    auto& f = sensor.sample;
    f = {static_cast<uint8_t>(humidity >> 8), static_cast<uint8_t>(humidity),
         static_cast<uint8_t>(t >> 8), static_cast<uint8_t>(t), 0};
    f[4] = static_cast<uint8_t>(f[0] + f[1] + f[2] + f[3]);
}

uint8_t AvrMcu::Hdc1080::finish(uint64_t cycle) {
    if (!powered || address != 0x40) return 2; // address NACK
    if (!tx_count) return 0;
    pointer = tx[0];
    if (pointer == 2 && tx_count == 3) {
        config = (tx[1] & 0x80) ? 0x1000 : (tx[1] & 0x10) << 8;
    } else if (tx_count != 1) return 3;
    if (pointer <= 1) {
        measured_t = temperature;
        measured_h = humidity;
        ready = cycle + (pointer == 0 && (config & 0x1000) ? 13000 : 6500) * 16;
    }
    return 0;
}

uint8_t AvrMcu::Hdc1080::request(uint8_t count, uint64_t cycle) {
    index = rx_count = 0;
    if (!powered || address != 0x40 || (pointer <= 1 && cycle < ready)) return 0;
    uint16_t value;
    switch (pointer) {
        case 0: value = measured_t; break;
        case 1: value = measured_h; break;
        case 2: value = config; break;
        case 0xfe: value = 0x5449; break;
        case 0xff: value = 0x1050; break;
        default: return 0;
    }
    rx = {static_cast<uint8_t>(value >> 8), static_cast<uint8_t>(value),
          static_cast<uint8_t>(measured_h >> 8), static_cast<uint8_t>(measured_h)};
    rx_count = std::min<uint8_t>(count, pointer == 0 && (config & 0x1000) ? 4 : 2);
    return rx_count;
}

// Observe DDR and PORT at instruction boundaries, independently of the SPICE slice.
void AvrMcu::Dht11::observe(uint64_t cycle, bool output, bool level) {
    if (output && !level) {
        if (!low) start = cycle;
        low = true;
        armed = false;
        response = 0;
        return;
    }
    if (low) {
        // Allow for the built-in delay loop's calibration tolerance.
        armed = cycle - start >= (extended ? 900u : 17500u) * 16;
        high = cycle;
        low = false;
    }
    if (!output && armed) {
        // The host may already have driven the line HIGH for the turnaround.
        if (cycle - high < 100 * 16) {
            frame = sample; // UI edits must not change a transmission in flight.
            response = high + 30 * 16;
        }
        armed = false;
    }
}

bool AvrMcu::Dht11::pulls_low(uint64_t cycle) const {
    if (!response || cycle < response || cycle - response > 5200 * 16) return false;
    auto us = (cycle - response) / 16;
    if (us < 160) return us < 80;
    us -= 160;
    for (auto byte : frame) {
        for (int bit = 7; bit >= 0; --bit) {
            if (us < 50) return true;
            us -= 50;
            const unsigned duration = (byte & (1 << bit)) ? 70 : 27;
            if (us < duration) return false;
            us -= duration;
        }
    }
    return us < 50;
}

void AvrMcu::write_external_pin(int32_t arduino_pin, int32_t level) {
    int port_id = -1, bit = -1;
    map_arduino_pin(arduino_pin, port_id, bit);
    if (port_id < 0) return;

    uint8_t mask = static_cast<uint8_t>(1u << bit);
    ext_pin_driven_[port_id] |= mask;
    if (level)
        ext_pin_level_[port_id] |= mask;
    else
        ext_pin_level_[port_id] &= static_cast<uint8_t>(~mask);
}

void AvrMcu::set_adc_voltage(int32_t adc_channel, double volts) {
    if (adc_channel >= 0 && adc_channel < 8)
        adc_volts_[adc_channel] = volts;
}

int32_t AvrMcu::uart_read(uint8_t* out_buf, int32_t max_len) {
    if (!out_buf || max_len <= 0) return 0;
    int32_t n = 0;
    while (n < max_len && !uart_tx_fifo_.empty()) {
        out_buf[n++] = uart_tx_fifo_.front();
        uart_tx_fifo_.pop_front();
    }
    return n;
}

int32_t AvrMcu::uart_write(const uint8_t* data, int32_t len) {
    if (!data || len <= 0) return 0;
    int32_t written = 0;
    for (int32_t i = 0; i < len; ++i) {
        if (uart_rx_fifo_.size() < 256) {
            uart_rx_fifo_.push_back(data[i]);
            ++written;
        }
    }
    if (!uart_rx_fifo_.empty())
        mem_[REG_UCSR0A] |= 0x80; // RXC0
    return written;
}

void AvrMcu::compute_effective_outputs(std::array<uint8_t, 3>& out_level, std::array<uint8_t, 3>& out_dir) const {
    out_dir[EF_PORT_B] = mem_[REG_DDRB];
    out_dir[EF_PORT_C] = mem_[REG_DDRC];
    out_dir[EF_PORT_D] = mem_[REG_DDRD];

    out_level[EF_PORT_B] = mem_[REG_PORTB];
    out_level[EF_PORT_C] = mem_[REG_PORTC];
    out_level[EF_PORT_D] = mem_[REG_PORTD];

    // Timer0 Hardware PWM overrides: OC0A = PD6 (D6), OC0B = PD5 (D5)
    uint8_t tccr0a = mem_[REG_TCCR0A];
    if ((mem_[REG_TCCR0B] & 0x07) != 0) {
        uint8_t tcnt0 = mem_[REG_TCNT0];
        uint8_t com0a = (tccr0a >> 6) & 0x03;
        if (com0a == 2 || com0a == 3) {
            bool active = (tcnt0 <= mem_[REG_OCR0A]) && (mem_[REG_OCR0A] > 0);
            if (com0a == 3) active = !active;
            if (active) out_level[EF_PORT_D] |= (1u << 6); else out_level[EF_PORT_D] &= ~(1u << 6);
        }
        uint8_t com0b = (tccr0a >> 4) & 0x03;
        if (com0b == 2 || com0b == 3) {
            bool active = (tcnt0 <= mem_[REG_OCR0B]) && (mem_[REG_OCR0B] > 0);
            if (com0b == 3) active = !active;
            if (active) out_level[EF_PORT_D] |= (1u << 5); else out_level[EF_PORT_D] &= ~(1u << 5);
        }
    }

    // Timer1 Hardware PWM overrides: OC1A = PB1 (D9), OC1B = PB2 (D10)
    uint8_t tccr1a = mem_[REG_TCCR1A];
    uint8_t tccr1b = mem_[REG_TCCR1B];
    if ((tccr1b & 0x07) != 0) {
        uint16_t tcnt1 = static_cast<uint16_t>(mem_[REG_TCNT1L] | (mem_[REG_TCNT1H] << 8));
        uint16_t ocr1a = static_cast<uint16_t>(mem_[REG_OCR1AL] | (mem_[REG_OCR1AH] << 8));
        uint16_t ocr1b = static_cast<uint16_t>(mem_[REG_OCR1BL] | (mem_[REG_OCR1BH] << 8));
        uint8_t com1a = (tccr1a >> 6) & 0x03;
        if (com1a == 2 || com1a == 3) {
            bool active = (tcnt1 <= ocr1a) && (ocr1a > 0);
            if (com1a == 3) active = !active;
            if (active) out_level[EF_PORT_B] |= (1u << 1); else out_level[EF_PORT_B] &= ~(1u << 1);
        }
        uint8_t com1b = (tccr1a >> 4) & 0x03;
        if (com1b == 2 || com1b == 3) {
            bool active = (tcnt1 <= ocr1b) && (ocr1b > 0);
            if (com1b == 3) active = !active;
            if (active) out_level[EF_PORT_B] |= (1u << 2); else out_level[EF_PORT_B] &= ~(1u << 2);
        }
    }

    // Timer2 Hardware PWM overrides: OC2A = PB3 (D11), OC2B = PD3 (D3)
    uint8_t tccr2a = mem_[REG_TCCR2A];
    if ((mem_[REG_TCCR2B] & 0x07) != 0) {
        uint8_t tcnt2 = mem_[REG_TCNT2];
        uint8_t com2a = (tccr2a >> 6) & 0x03;
        if (com2a == 2 || com2a == 3) {
            bool active = (tcnt2 <= mem_[REG_OCR2A]) && (mem_[REG_OCR2A] > 0);
            if (com2a == 3) active = !active;
            if (active) out_level[EF_PORT_B] |= (1u << 3); else out_level[EF_PORT_B] &= ~(1u << 3);
        }
        uint8_t com2b = (tccr2a >> 4) & 0x03;
        if (com2b == 2 || com2b == 3) {
            bool active = (tcnt2 <= mem_[REG_OCR2B]) && (mem_[REG_OCR2B] > 0);
            if (com2b == 3) active = !active;
            if (active) out_level[EF_PORT_D] |= (1u << 3); else out_level[EF_PORT_D] &= ~(1u << 3);
        }
    }
}

uint8_t AvrMcu::read_port_effective(int32_t port_id) const {
    if (port_id < 0 || port_id > 2) return 0;
    std::array<uint8_t, 3> lvl{}, dir{};
    compute_effective_outputs(lvl, dir);
    return lvl[port_id] & dir[port_id];
}

uint8_t AvrMcu::read_ddr(int32_t port_id) const {
    if (port_id == EF_PORT_B) return mem_[REG_DDRB];
    if (port_id == EF_PORT_C) return mem_[REG_DDRC];
    if (port_id == EF_PORT_D) return mem_[REG_DDRD];
    return 0;
}

uint8_t AvrMcu::read_port_latch(int32_t port_id) const {
    if (port_id < 0 || port_id > 2) return 0;
    std::array<uint8_t, 3> lvl{}, dir{};
    compute_effective_outputs(lvl, dir);
    return lvl[port_id];
}

double AvrMcu::get_pin_duty(int32_t arduino_pin) const {
    if (arduino_pin < 0 || arduino_pin >= 20 || slice_total_cycles_ == 0)
        return 0.0;
    return static_cast<double>(slice_high_cycles_[arduino_pin]) / static_cast<double>(slice_total_cycles_);
}

int32_t AvrMcu::poll_pin_events(EfPinEvent* out_events, int32_t max_events) {
    if (!out_events || max_events <= 0) {
        pin_events_.clear();
        return 0;
    }
    int32_t count = std::min<int32_t>(static_cast<int32_t>(pin_events_.size()), max_events);
    if (count > 0) {
        std::memcpy(out_events, pin_events_.data(), static_cast<size_t>(count) * sizeof(EfPinEvent));
        pin_events_.erase(pin_events_.begin(), pin_events_.begin() + count);
    }
    return count;
}

uint8_t AvrMcu::read_data(uint16_t addr) {
    if (addr >= SRAM_SIZE) return 0;

    if (addr == 0xE4) return hdc_.rx_count - hdc_.index;
    if (addr == 0xE5) return hdc_.index < hdc_.rx_count ? hdc_.rx[hdc_.index++] : 0xff;
    // Simulator-only latched 16-bit microsecond clock in unused I/O space.
    if (addr == 0xF0) {
        const auto us = total_cycles_ / 16;
        micros_high_ = static_cast<uint8_t>(us >> 8);
        return static_cast<uint8_t>(us);
    }
    if (addr == 0xF1) return micros_high_;

    if (addr == REG_PINB || addr == REG_PINC || addr == REG_PIND) {
        int pid = (addr == REG_PINB) ? EF_PORT_B : (addr == REG_PINC ? EF_PORT_C : EF_PORT_D);
        std::array<uint8_t, 3> out_lvl{}, out_dir{};
        compute_effective_outputs(out_lvl, out_dir);
        uint8_t d = out_dir[pid];
        uint8_t p = out_lvl[pid];
        uint8_t ext = (ext_pin_level_[pid] & ext_pin_driven_[pid]) | (p & static_cast<uint8_t>(~ext_pin_driven_[pid]));
        for (const auto& sensor : sensors_)
            if (sensor.port == pid && sensor.pulls_low(total_cycles_)) ext &= ~sensor.mask;
        return static_cast<uint8_t>((p & d) | (ext & ~d));
    }

    if (addr == REG_TCNT1L) {
        timer1_temp_ = mem_[REG_TCNT1H];
        return mem_[REG_TCNT1L];
    }
    if (addr == REG_TCNT1H) return timer1_temp_;

    if (addr == REG_ICR1L) {
        timer1_temp_ = mem_[REG_ICR1H];
        return mem_[REG_ICR1L];
    }
    if (addr == REG_ICR1H) return timer1_temp_;

    if (addr == REG_UDR0) {
        if (uart_rx_fifo_.empty()) return 0;
        uint8_t b = uart_rx_fifo_.front();
        uart_rx_fifo_.pop_front();
        if (uart_rx_fifo_.empty()) mem_[REG_UCSR0A] &= static_cast<uint8_t>(~0x80);
        return b;
    }

    return mem_[addr];
}

void AvrMcu::write_data(uint16_t addr, uint8_t val) {
    if (addr >= SRAM_SIZE) return;

    // Simulator-only Wire transaction registers, separate from AVR TWI.
    if (addr == 0xE0) { hdc_.address = val; hdc_.tx_count = 0; return; }
    if (addr == 0xE1) {
        if (hdc_.tx_count < hdc_.tx.size()) hdc_.tx[hdc_.tx_count++] = val;
        else hdc_.tx_count = 4;
        return;
    }
    if (addr == 0xE2) { mem_[addr] = hdc_.finish(total_cycles_); return; }
    if (addr == 0xE3) { mem_[addr] = hdc_.request(val, total_cycles_); return; }

    // PINx write toggles PORTx bits where written bit is 1
    if (addr == REG_PINB) { mem_[REG_PORTB] ^= val; return; }
    if (addr == REG_PINC) { mem_[REG_PORTC] ^= val; return; }
    if (addr == REG_PIND) { mem_[REG_PORTD] ^= val; return; }

    // TIFRx write clears flagged bits by writing 1
    if (addr == REG_TIFR0 || addr == REG_TIFR1 || addr == REG_TIFR2) {
        mem_[addr] &= static_cast<uint8_t>(~val);
        return;
    }

    // 16-bit Timer1 TEMP latch handling
    if (addr == REG_TCNT1H || addr == REG_ICR1H || addr == REG_OCR1AH || addr == REG_OCR1BH) {
        timer1_temp_ = val;
        mem_[addr] = val;
        return;
    }
    if (addr == REG_TCNT1L) { mem_[REG_TCNT1L] = val; mem_[REG_TCNT1H] = timer1_temp_; return; }
    if (addr == REG_ICR1L)  { mem_[REG_ICR1L]  = val; mem_[REG_ICR1H]  = timer1_temp_; return; }
    if (addr == REG_OCR1AL) { mem_[REG_OCR1AL] = val; mem_[REG_OCR1AH] = timer1_temp_; return; }
    if (addr == REG_OCR1BL) { mem_[REG_OCR1BL] = val; mem_[REG_OCR1BH] = timer1_temp_; return; }

    // ADC start conversion
    if (addr == REG_ADCSRA) {
        bool write_adif = (val & 0x10) != 0;
        uint8_t old = mem_[REG_ADCSRA];
        uint8_t next = static_cast<uint8_t>(val & ~0x10);
        if (!write_adif) next |= (old & 0x10);
        if ((next & 0xC0) == 0xC0 && adc_cycles_remaining_ == 0) {
            adc_cycles_remaining_ = 200; // fast responsive ADC conversion
        }
        mem_[REG_ADCSRA] = next;
        return;
    }

    // USART0 TX
    if (addr == REG_UDR0) {
        if (uart_tx_fifo_.size() < 4096)
            uart_tx_fifo_.push_back(val);
        mem_[REG_UCSR0A] |= 0x60; // TXC0 | UDRE0
        return;
    }
    if (addr == REG_UCSR0A) {
        // Writing 1 to TXC0 (bit 6) clears TXC0
        if (val & 0x40) mem_[REG_UCSR0A] &= static_cast<uint8_t>(~0x40);
        return;
    }

    mem_[addr] = val;
}

void AvrMcu::push_u8(uint8_t v) {
    uint16_t s = sp();
    write_data(s, v);
    set_sp(static_cast<uint16_t>(s - 1));
}

uint8_t AvrMcu::pop_u8() {
    uint16_t s = static_cast<uint16_t>(sp() + 1);
    set_sp(s);
    return read_data(s);
}

void AvrMcu::push_pc(uint32_t ret_pc) {
    push_u8(static_cast<uint8_t>(ret_pc & 0xFF));
    push_u8(static_cast<uint8_t>((ret_pc >> 8) & 0xFF));
}

uint32_t AvrMcu::pop_pc() {
    uint8_t hi = pop_u8();
    uint8_t lo = pop_u8();
    return static_cast<uint32_t>((hi << 8) | lo);
}

bool AvrMcu::is_two_word_opcode(uint16_t op) {
    if ((op & 0xFE0F) == 0x9000) return true; // LDS
    if ((op & 0xFE0F) == 0x9200) return true; // STS
    if ((op & 0xFE0E) == 0x940C) return true; // JMP
    if ((op & 0xFE0E) == 0x940E) return true; // CALL
    return false;
}

void AvrMcu::update_flags_add(uint8_t r, uint8_t rd, uint8_t rr) {
    uint8_t s = sreg() & static_cast<uint8_t>(~(SREG_H | SREG_S | SREG_V | SREG_N | SREG_Z | SREG_C));
    bool h = (((rd & rr) | (rr & ~r) | (~r & rd)) & 0x08) != 0;
    bool c = (((rd & rr) | (rr & ~r) | (~r & rd)) & 0x80) != 0;
    bool v = (((rd & rr & ~r) | (~rd & ~rr & r)) & 0x80) != 0;
    bool n = (r & 0x80) != 0;
    bool z = (r == 0);
    bool sv = n ^ v;
    if (h) s |= SREG_H;
    if (sv) s |= SREG_S;
    if (v) s |= SREG_V;
    if (n) s |= SREG_N;
    if (z) s |= SREG_Z;
    if (c) s |= SREG_C;
    set_sreg(s);
}

void AvrMcu::update_flags_sub(uint8_t r, uint8_t rd, uint8_t rr, bool carry_in, bool keep_z_if_zero) {
    uint8_t old_s = sreg();
    uint8_t s = old_s & static_cast<uint8_t>(~(SREG_H | SREG_S | SREG_V | SREG_N | SREG_Z | SREG_C));
    bool h = (((~rd & rr) | (rr & r) | (r & ~rd)) & 0x08) != 0;
    bool c = (((~rd & rr) | (rr & r) | (r & ~rd)) & 0x80) != 0;
    bool v = (((rd & ~rr & ~r) | (~rd & rr & r)) & 0x80) != 0;
    bool n = (r & 0x80) != 0;
    bool z = keep_z_if_zero ? ((r == 0) && ((old_s & SREG_Z) != 0)) : (r == 0);
    bool sv = n ^ v;
    if (h) s |= SREG_H;
    if (sv) s |= SREG_S;
    if (v) s |= SREG_V;
    if (n) s |= SREG_N;
    if (z) s |= SREG_Z;
    if (c) s |= SREG_C;
    (void)carry_in;
    set_sreg(s);
}

void AvrMcu::update_flags_logic(uint8_t r) {
    uint8_t s = sreg() & static_cast<uint8_t>(~(SREG_S | SREG_V | SREG_N | SREG_Z));
    bool n = (r & 0x80) != 0;
    if (n) s |= (SREG_N | SREG_S);
    if (r == 0) s |= SREG_Z;
    set_sreg(s);
}

void AvrMcu::update_flags_shift(uint8_t r, uint8_t c_bit, bool /*arithmetic*/) {
    uint8_t s = sreg() & static_cast<uint8_t>(~(SREG_S | SREG_V | SREG_N | SREG_Z | SREG_C));
    bool n = (r & 0x80) != 0;
    bool c = c_bit != 0;
    bool v = n ^ c;
    bool sv = n ^ v;
    if (c) s |= SREG_C;
    if (r == 0) s |= SREG_Z;
    if (n) s |= SREG_N;
    if (v) s |= SREG_V;
    if (sv) s |= SREG_S;
    set_sreg(s);
}

int32_t AvrMcu::exec_one_instruction() {
    if (pc_ >= FLASH_WORDS) pc_ %= FLASH_WORDS;
    uint16_t op = flash_[pc_];
    if (op == 0xFFFF) {
        ++pc_;
        return 1;
    }

    uint32_t next_pc = pc_ + 1;
    int32_t cycles = 1;

    auto fetch_word = [&]() -> uint16_t {
        uint16_t w = (next_pc < FLASH_WORDS) ? flash_[next_pc] : 0;
        ++next_pc;
        return w;
    };

    auto skip_next = [&]() {
        uint16_t skip_op = (next_pc < FLASH_WORDS) ? flash_[next_pc] : 0;
        if (is_two_word_opcode(skip_op)) {
            next_pc += 2;
            cycles += 2;
        } else {
            next_pc += 1;
            cycles += 1;
        }
    };

    uint8_t top4 = static_cast<uint8_t>(op >> 12);

    switch (top4) {
    case 0x0: {
        if (op == 0x0000) { // NOP
            break;
        }
        uint8_t sub = static_cast<uint8_t>((op >> 8) & 0x0F);
        if (sub == 0x1) { // MOVW
            int d = ((op >> 4) & 0x0F) * 2;
            int r = (op & 0x0F) * 2;
            mem_[d] = mem_[r];
            mem_[d + 1] = mem_[r + 1];
        } else if (sub == 0x2) { // MULS
            int8_t rd = static_cast<int8_t>(mem_[16 + ((op >> 4) & 0x0F)]);
            int8_t rr = static_cast<int8_t>(mem_[16 + (op & 0x0F)]);
            int16_t prod = static_cast<int16_t>(rd * rr);
            set_reg16(0, static_cast<uint16_t>(prod));
            uint8_t s = sreg() & static_cast<uint8_t>(~(SREG_C | SREG_Z));
            if (prod == 0) s |= SREG_Z;
            if (prod < 0) s |= SREG_C;
            set_sreg(s);
            cycles = 2;
        } else if (sub >= 0x4 && sub <= 0x7) { // CPC
            int d = (op >> 4) & 0x1F;
            int r = ((op & 0x0200) >> 5) | (op & 0x0F);
            uint8_t c = (sreg() & SREG_C) ? 1 : 0;
            uint8_t rd = mem_[d], rr = mem_[r];
            uint8_t res = static_cast<uint8_t>(rd - rr - c);
            update_flags_sub(res, rd, rr, c != 0, true);
        } else if (sub >= 0x8 && sub <= 0xB) { // SBC
            int d = (op >> 4) & 0x1F;
            int r = ((op & 0x0200) >> 5) | (op & 0x0F);
            uint8_t c = (sreg() & SREG_C) ? 1 : 0;
            uint8_t rd = mem_[d], rr = mem_[r];
            uint8_t res = static_cast<uint8_t>(rd - rr - c);
            mem_[d] = res;
            update_flags_sub(res, rd, rr, c != 0, true);
        } else if (sub >= 0xC) { // ADD
            int d = (op >> 4) & 0x1F;
            int r = ((op & 0x0200) >> 5) | (op & 0x0F);
            uint8_t rd = mem_[d], rr = mem_[r];
            uint8_t res = static_cast<uint8_t>(rd + rr);
            mem_[d] = res;
            update_flags_add(res, rd, rr);
        }
        break;
    }

    case 0x1: {
        uint8_t sub = static_cast<uint8_t>((op >> 10) & 0x03);
        int d = (op >> 4) & 0x1F;
        int r = ((op & 0x0200) >> 5) | (op & 0x0F);
        if (sub == 0) { // CPSE
            if (mem_[d] == mem_[r]) skip_next();
        } else if (sub == 1) { // CP
            uint8_t rd = mem_[d], rr = mem_[r];
            update_flags_sub(static_cast<uint8_t>(rd - rr), rd, rr, false, false);
        } else if (sub == 2) { // SUB
            uint8_t rd = mem_[d], rr = mem_[r];
            uint8_t res = static_cast<uint8_t>(rd - rr);
            mem_[d] = res;
            update_flags_sub(res, rd, rr, false, false);
        } else { // ADC
            uint8_t c = (sreg() & SREG_C) ? 1 : 0;
            uint8_t rd = mem_[d], rr = mem_[r];
            uint8_t res = static_cast<uint8_t>(rd + rr + c);
            mem_[d] = res;
            update_flags_add(res, rd, rr);
        }
        break;
    }

    case 0x2: {
        uint8_t sub = static_cast<uint8_t>((op >> 10) & 0x03);
        int d = (op >> 4) & 0x1F;
        int r = ((op & 0x0200) >> 5) | (op & 0x0F);
        if (sub == 0) { // AND
            mem_[d] &= mem_[r];
            update_flags_logic(mem_[d]);
        } else if (sub == 1) { // EOR
            mem_[d] ^= mem_[r];
            update_flags_logic(mem_[d]);
        } else if (sub == 2) { // OR
            mem_[d] |= mem_[r];
            update_flags_logic(mem_[d]);
        } else { // MOV
            mem_[d] = mem_[r];
        }
        break;
    }

    case 0x3: { // CPI Rd, K
        int d = 16 + ((op >> 4) & 0x0F);
        uint8_t k = static_cast<uint8_t>(((op & 0x0F00) >> 4) | (op & 0x0F));
        uint8_t rd = mem_[d];
        update_flags_sub(static_cast<uint8_t>(rd - k), rd, k, false, false);
        break;
    }

    case 0x4: { // SBCI Rd, K
        int d = 16 + ((op >> 4) & 0x0F);
        uint8_t k = static_cast<uint8_t>(((op & 0x0F00) >> 4) | (op & 0x0F));
        uint8_t c = (sreg() & SREG_C) ? 1 : 0;
        uint8_t rd = mem_[d];
        uint8_t res = static_cast<uint8_t>(rd - k - c);
        mem_[d] = res;
        update_flags_sub(res, rd, k, c != 0, true);
        break;
    }

    case 0x5: { // SUBI Rd, K
        int d = 16 + ((op >> 4) & 0x0F);
        uint8_t k = static_cast<uint8_t>(((op & 0x0F00) >> 4) | (op & 0x0F));
        uint8_t rd = mem_[d];
        uint8_t res = static_cast<uint8_t>(rd - k);
        mem_[d] = res;
        update_flags_sub(res, rd, k, false, false);
        break;
    }

    case 0x6: { // ORI Rd, K
        int d = 16 + ((op >> 4) & 0x0F);
        uint8_t k = static_cast<uint8_t>(((op & 0x0F00) >> 4) | (op & 0x0F));
        mem_[d] |= k;
        update_flags_logic(mem_[d]);
        break;
    }

    case 0x7: { // ANDI Rd, K
        int d = 16 + ((op >> 4) & 0x0F);
        uint8_t k = static_cast<uint8_t>(((op & 0x0F00) >> 4) | (op & 0x0F));
        mem_[d] &= k;
        update_flags_logic(mem_[d]);
        break;
    }

    case 0x8:
    case 0xA: { // LDD / STD (Y/Z + q)
        uint16_t q = static_cast<uint16_t>(((op & 0x2000) >> 8) | ((op & 0x0C00) >> 7) | (op & 0x0007));
        int reg = (op >> 4) & 0x1F;
        uint16_t base = ((op & 0x0008) != 0) ? reg16(28) : reg16(30); // Y=28, Z=30
        uint16_t addr = static_cast<uint16_t>(base + q);
        if ((op & 0x0200) == 0) {
            mem_[reg] = read_data(addr);
        } else {
            write_data(addr, mem_[reg]);
        }
        cycles = 2;
        break;
    }

    case 0x9: {
        uint16_t hi_bits = op & 0xFE00;
        if (hi_bits == 0x9000 || hi_bits == 0x9200) {
            bool is_store = (hi_bits == 0x9200);
            int reg = (op >> 4) & 0x1F;
            uint8_t mode = static_cast<uint8_t>(op & 0x0F);
            switch (mode) {
            case 0x0: { // LDS / STS
                uint16_t addr = fetch_word();
                if (is_store) write_data(addr, mem_[reg]);
                else mem_[reg] = read_data(addr);
                cycles = 2;
                break;
            }
            case 0x1: { // LD Z+ / ST Z+
                uint16_t z = reg16(30);
                if (is_store) write_data(z, mem_[reg]); else mem_[reg] = read_data(z);
                set_reg16(30, static_cast<uint16_t>(z + 1));
                cycles = 2;
                break;
            }
            case 0x2: { // LD -Z / ST -Z
                uint16_t z = static_cast<uint16_t>(reg16(30) - 1);
                set_reg16(30, z);
                if (is_store) write_data(z, mem_[reg]); else mem_[reg] = read_data(z);
                cycles = 2;
                break;
            }
            case 0x4: { // LPM Rd, Z
                uint16_t z = reg16(30);
                uint16_t w = ((z >> 1) < FLASH_WORDS) ? flash_[z >> 1] : 0;
                mem_[reg] = static_cast<uint8_t>((z & 1) ? (w >> 8) : (w & 0xFF));
                cycles = 3;
                break;
            }
            case 0x5: { // LPM Rd, Z+
                uint16_t z = reg16(30);
                uint16_t w = ((z >> 1) < FLASH_WORDS) ? flash_[z >> 1] : 0;
                mem_[reg] = static_cast<uint8_t>((z & 1) ? (w >> 8) : (w & 0xFF));
                set_reg16(30, static_cast<uint16_t>(z + 1));
                cycles = 3;
                break;
            }
            case 0x9: { // LD Y+ / ST Y+
                uint16_t y = reg16(28);
                if (is_store) write_data(y, mem_[reg]); else mem_[reg] = read_data(y);
                set_reg16(28, static_cast<uint16_t>(y + 1));
                cycles = 2;
                break;
            }
            case 0xA: { // LD -Y / ST -Y
                uint16_t y = static_cast<uint16_t>(reg16(28) - 1);
                set_reg16(28, y);
                if (is_store) write_data(y, mem_[reg]); else mem_[reg] = read_data(y);
                cycles = 2;
                break;
            }
            case 0xC: { // LD X / ST X
                uint16_t x = reg16(26);
                if (is_store) write_data(x, mem_[reg]); else mem_[reg] = read_data(x);
                cycles = 2;
                break;
            }
            case 0xD: { // LD X+ / ST X+
                uint16_t x = reg16(26);
                if (is_store) write_data(x, mem_[reg]); else mem_[reg] = read_data(x);
                set_reg16(26, static_cast<uint16_t>(x + 1));
                cycles = 2;
                break;
            }
            case 0xE: { // LD -X / ST -X
                uint16_t x = static_cast<uint16_t>(reg16(26) - 1);
                set_reg16(26, x);
                if (is_store) write_data(x, mem_[reg]); else mem_[reg] = read_data(x);
                cycles = 2;
                break;
            }
            case 0xF: { // POP / PUSH
                if (is_store) push_u8(mem_[reg]); else mem_[reg] = pop_u8();
                cycles = 2;
                break;
            }
            }
        } else if ((op & 0xFE00) == 0x9400) {
            if ((op & 0x000E) == 0x000C) { // JMP
                uint32_t k_hi = static_cast<uint32_t>(((op & 0x01F0) >> 3) | (op & 0x0001));
                uint16_t k_lo = fetch_word();
                next_pc = ((k_hi << 16) | k_lo) % FLASH_WORDS;
                cycles = 3;
            } else if ((op & 0x000E) == 0x000E) { // CALL
                uint32_t k_hi = static_cast<uint32_t>(((op & 0x01F0) >> 3) | (op & 0x0001));
                uint16_t k_lo = fetch_word();
                push_pc(next_pc);
                next_pc = ((k_hi << 16) | k_lo) % FLASH_WORDS;
                cycles = 4;
            } else if ((op & 0xFF0F) == 0x9408) {
                uint8_t sbit = static_cast<uint8_t>((op >> 4) & 0x07);
                if (op & 0x0080)
                    set_sreg(sreg() & static_cast<uint8_t>(~(1u << sbit))); // BCLR
                else
                    set_sreg(sreg() | static_cast<uint8_t>(1u << sbit)); // BSET
            } else if (op == 0x9409) { // IJMP
                next_pc = reg16(30) % FLASH_WORDS;
                cycles = 2;
            } else if (op == 0x9509) { // ICALL
                push_pc(next_pc);
                next_pc = reg16(30) % FLASH_WORDS;
                cycles = 3;
            } else if (op == 0x9508) { // RET
                next_pc = pop_pc();
                cycles = 4;
            } else if (op == 0x9518) { // RETI
                next_pc = pop_pc();
                set_sreg(sreg() | SREG_I);
                cycles = 4;
            } else if (op == 0x95C8) { // LPM R0, Z
                uint16_t z = reg16(30);
                uint16_t w = ((z >> 1) < FLASH_WORDS) ? flash_[z >> 1] : 0;
                mem_[0] = static_cast<uint8_t>((z & 1) ? (w >> 8) : (w & 0xFF));
                cycles = 3;
            } else if (op == 0x9588 || op == 0x9598 || op == 0x95A8) {
                // SLEEP, BREAK, WDR
                cycles = 1;
            } else {
                int d = (op >> 4) & 0x1F;
                uint8_t op4 = static_cast<uint8_t>(op & 0x0F);
                uint8_t rd = mem_[d];
                switch (op4) {
                case 0x0: { // COM
                    uint8_t r = static_cast<uint8_t>(~rd);
                    mem_[d] = r;
                    update_flags_logic(r);
                    set_sreg(sreg() | SREG_C);
                    break;
                }
                case 0x1: { // NEG
                    uint8_t r = static_cast<uint8_t>(0 - rd);
                    mem_[d] = r;
                    update_flags_sub(r, 0, rd, false, false);
                    break;
                }
                case 0x2: { // SWAP
                    mem_[d] = static_cast<uint8_t>((rd << 4) | (rd >> 4));
                    break;
                }
                case 0x3: { // INC
                    uint8_t r = static_cast<uint8_t>(rd + 1);
                    mem_[d] = r;
                    uint8_t s = sreg() & static_cast<uint8_t>(~(SREG_S | SREG_V | SREG_N | SREG_Z));
                    bool v = (rd == 0x7F);
                    bool n = (r & 0x80) != 0;
                    if (v) s |= SREG_V;
                    if (n) s |= SREG_N;
                    if (r == 0) s |= SREG_Z;
                    if (n ^ v) s |= SREG_S;
                    set_sreg(s);
                    break;
                }
                case 0x5: { // ASR
                    uint8_t r = static_cast<uint8_t>((rd >> 1) | (rd & 0x80));
                    mem_[d] = r;
                    update_flags_shift(r, rd & 1, true);
                    break;
                }
                case 0x6: { // LSR
                    uint8_t r = static_cast<uint8_t>(rd >> 1);
                    mem_[d] = r;
                    update_flags_shift(r, rd & 1, false);
                    break;
                }
                case 0x7: { // ROR
                    uint8_t cin = (sreg() & SREG_C) ? 0x80 : 0;
                    uint8_t r = static_cast<uint8_t>((rd >> 1) | cin);
                    mem_[d] = r;
                    update_flags_shift(r, rd & 1, false);
                    break;
                }
                case 0xA: { // DEC
                    uint8_t r = static_cast<uint8_t>(rd - 1);
                    mem_[d] = r;
                    uint8_t s = sreg() & static_cast<uint8_t>(~(SREG_S | SREG_V | SREG_N | SREG_Z));
                    bool v = (rd == 0x80);
                    bool n = (r & 0x80) != 0;
                    if (v) s |= SREG_V;
                    if (n) s |= SREG_N;
                    if (r == 0) s |= SREG_Z;
                    if (n ^ v) s |= SREG_S;
                    set_sreg(s);
                    break;
                }
                }
            }
        } else if ((op & 0xFF00) == 0x9600) { // ADIW
            int r = 24 + ((op >> 4) & 0x03) * 2;
            uint8_t k = static_cast<uint8_t>(((op & 0x00C0) >> 2) | (op & 0x0F));
            uint16_t rd = reg16(r);
            uint32_t res = static_cast<uint32_t>(rd) + k;
            set_reg16(r, static_cast<uint16_t>(res & 0xFFFF));
            uint8_t s = sreg() & static_cast<uint8_t>(~(SREG_S | SREG_V | SREG_N | SREG_Z | SREG_C));
            bool v = ((~rd & res) & 0x8000) != 0;
            bool c = ((rd & ~res) & 0x8000) != 0;
            bool n = (res & 0x8000) != 0;
            if (c) s |= SREG_C;
            if ((res & 0xFFFF) == 0) s |= SREG_Z;
            if (n) s |= SREG_N;
            if (v) s |= SREG_V;
            if (n ^ v) s |= SREG_S;
            set_sreg(s);
            cycles = 2;
        } else if ((op & 0xFF00) == 0x9700) { // SBIW
            int r = 24 + ((op >> 4) & 0x03) * 2;
            uint8_t k = static_cast<uint8_t>(((op & 0x00C0) >> 2) | (op & 0x0F));
            uint16_t rd = reg16(r);
            uint32_t res = static_cast<uint32_t>(rd) - k;
            set_reg16(r, static_cast<uint16_t>(res & 0xFFFF));
            uint8_t s = sreg() & static_cast<uint8_t>(~(SREG_S | SREG_V | SREG_N | SREG_Z | SREG_C));
            bool v = ((rd & ~res) & 0x8000) != 0;
            bool c = ((~rd & res) & 0x8000) != 0;
            bool n = (res & 0x8000) != 0;
            if (c) s |= SREG_C;
            if ((res & 0xFFFF) == 0) s |= SREG_Z;
            if (n) s |= SREG_N;
            if (v) s |= SREG_V;
            if (n ^ v) s |= SREG_S;
            set_sreg(s);
            cycles = 2;
        } else if ((op & 0xFC00) == 0x9800) {
            uint8_t io_a = static_cast<uint8_t>((op >> 3) & 0x1F);
            uint8_t bit = static_cast<uint8_t>(op & 0x07);
            uint8_t sub = static_cast<uint8_t>((op >> 8) & 0x03);
            uint8_t mask = static_cast<uint8_t>(1u << bit);
            if (sub == 0) { // CBI
                write_io(io_a, read_io(io_a) & static_cast<uint8_t>(~mask));
                cycles = 2;
            } else if (sub == 1) { // SBIC
                if ((read_io(io_a) & mask) == 0) skip_next();
            } else if (sub == 2) { // SBI
                write_io(io_a, read_io(io_a) | mask);
                cycles = 2;
            } else { // SBIS
                if ((read_io(io_a) & mask) != 0) skip_next();
            }
        } else if ((op & 0xFC00) == 0x9C00) { // MUL
            int d = (op >> 4) & 0x1F;
            int r = ((op & 0x0200) >> 5) | (op & 0x0F);
            uint16_t prod = static_cast<uint16_t>(mem_[d]) * static_cast<uint16_t>(mem_[r]);
            set_reg16(0, prod);
            uint8_t s = sreg() & static_cast<uint8_t>(~(SREG_C | SREG_Z));
            if (prod == 0) s |= SREG_Z;
            if (prod & 0x8000) s |= SREG_C;
            set_sreg(s);
            cycles = 2;
        }
        break;
    }

    case 0xB: { // IN / OUT
        uint8_t io_a = static_cast<uint8_t>(((op >> 5) & 0x30) | (op & 0x0F));
        int reg = (op >> 4) & 0x1F;
        if ((op & 0x0800) == 0)
            mem_[reg] = read_io(io_a);
        else
            write_io(io_a, mem_[reg]);
        break;
    }

    case 0xC: { // RJMP
        int16_t rel = static_cast<int16_t>(op & 0x0FFF);
        if (rel & 0x0800) rel |= static_cast<int16_t>(0xF000);
        next_pc = static_cast<uint32_t>(static_cast<int32_t>(next_pc) + rel) % FLASH_WORDS;
        cycles = 2;
        break;
    }

    case 0xD: { // RCALL
        int16_t rel = static_cast<int16_t>(op & 0x0FFF);
        if (rel & 0x0800) rel |= static_cast<int16_t>(0xF000);
        push_pc(next_pc);
        next_pc = static_cast<uint32_t>(static_cast<int32_t>(next_pc) + rel) % FLASH_WORDS;
        cycles = 3;
        break;
    }

    case 0xE: { // LDI
        int d = 16 + ((op >> 4) & 0x0F);
        uint8_t k = static_cast<uint8_t>(((op & 0x0F00) >> 4) | (op & 0x0F));
        mem_[d] = k;
        break;
    }

    case 0xF: {
        uint8_t sub = static_cast<uint8_t>((op >> 10) & 0x03);
        if (sub == 0 || sub == 1) { // BRBS / BRBC
            uint8_t sbit = static_cast<uint8_t>(op & 0x07);
            bool bit_set = (sreg() & (1u << sbit)) != 0;
            bool take = (sub == 0) ? bit_set : !bit_set;
            if (take) {
                int8_t rel = static_cast<int8_t>((op >> 3) & 0x7F);
                if (rel & 0x40) rel |= static_cast<int8_t>(0x80);
                next_pc = static_cast<uint32_t>(static_cast<int32_t>(next_pc) + rel) % FLASH_WORDS;
                cycles = 2;
            }
        } else {
            int reg = (op >> 4) & 0x1F;
            uint8_t bit = static_cast<uint8_t>(op & 0x07);
            uint8_t sub2 = static_cast<uint8_t>((op >> 9) & 0x07);
            if (sub2 == 4) { // BLD
                if (sreg() & SREG_T) mem_[reg] |= static_cast<uint8_t>(1u << bit);
                else mem_[reg] &= static_cast<uint8_t>(~(1u << bit));
            } else if (sub2 == 5) { // BST
                if (mem_[reg] & (1u << bit)) set_sreg(sreg() | SREG_T);
                else set_sreg(sreg() & static_cast<uint8_t>(~SREG_T));
            } else if (sub2 == 6) { // SBRC
                if ((mem_[reg] & (1u << bit)) == 0) skip_next();
            } else if (sub2 == 7) { // SBRS
                if ((mem_[reg] & (1u << bit)) != 0) skip_next();
            }
        }
        break;
    }
    }

    pc_ = next_pc;
    return cycles;
}

void AvrMcu::tick_timer0(uint32_t old_div, uint32_t new_div) {
    uint8_t cs = mem_[REG_TCCR0B] & 0x07;
    uint32_t ticks = 0;
    if (cs == 1) ticks = new_div - old_div;
    else if (cs == 2) ticks = (new_div / 8) - (old_div / 8);
    else if (cs == 3) ticks = (new_div / 64) - (old_div / 64);
    else if (cs == 4) ticks = (new_div / 256) - (old_div / 256);
    else if (cs == 5) ticks = (new_div / 1024) - (old_div / 1024);
    if (ticks == 0) return;

    uint8_t wgm = static_cast<uint8_t>((mem_[REG_TCCR0A] & 0x03) | ((mem_[REG_TCCR0B] & 0x08) >> 1));
    uint8_t top = (wgm == 2 || wgm == 5 || wgm == 7) ? mem_[REG_OCR0A] : 0xFF;
    uint32_t cur = mem_[REG_TCNT0];

    for (uint32_t t = 0; t < ticks; ++t) {
        if (cur == mem_[REG_OCR0A]) mem_[REG_TIFR0] |= 0x02; // OCF0A
        if (cur == mem_[REG_OCR0B]) mem_[REG_TIFR0] |= 0x04; // OCF0B
        if (cur >= top) {
            cur = 0;
            mem_[REG_TIFR0] |= 0x01; // TOV0
        } else {
            ++cur;
        }
    }
    mem_[REG_TCNT0] = static_cast<uint8_t>(cur);
}

void AvrMcu::tick_timer1(uint32_t old_div, uint32_t new_div) {
    uint8_t cs = mem_[REG_TCCR1B] & 0x07;
    uint32_t ticks = 0;
    if (cs == 1) ticks = new_div - old_div;
    else if (cs == 2) ticks = (new_div / 8) - (old_div / 8);
    else if (cs == 3) ticks = (new_div / 64) - (old_div / 64);
    else if (cs == 4) ticks = (new_div / 256) - (old_div / 256);
    else if (cs == 5) ticks = (new_div / 1024) - (old_div / 1024);
    if (ticks == 0) return;

    uint8_t wgm = static_cast<uint8_t>((mem_[REG_TCCR1A] & 0x03) | ((mem_[REG_TCCR1B] & 0x18) >> 1));
    uint16_t ocr1a = static_cast<uint16_t>(mem_[REG_OCR1AL] | (mem_[REG_OCR1AH] << 8));
    uint16_t ocr1b = static_cast<uint16_t>(mem_[REG_OCR1BL] | (mem_[REG_OCR1BH] << 8));
    uint16_t icr1  = static_cast<uint16_t>(mem_[REG_ICR1L]  | (mem_[REG_ICR1H]  << 8));

    uint16_t top = 0xFFFF;
    if (wgm == 4 || wgm == 15) top = ocr1a;
    else if (wgm == 12 || wgm == 14 || wgm == 10) top = icr1;
    else if (wgm == 5) top = 0x00FF;
    else if (wgm == 6) top = 0x01FF;
    else if (wgm == 7) top = 0x03FF;

    uint32_t cur = static_cast<uint32_t>(mem_[REG_TCNT1L] | (mem_[REG_TCNT1H] << 8));
    for (uint32_t t = 0; t < ticks; ++t) {
        if (cur == ocr1a) mem_[REG_TIFR1] |= 0x02; // OCF1A
        if (cur == ocr1b) mem_[REG_TIFR1] |= 0x04; // OCF1B
        if (cur >= top) {
            cur = 0;
            mem_[REG_TIFR1] |= 0x01; // TOV1
        } else {
            ++cur;
        }
    }
    mem_[REG_TCNT1L] = static_cast<uint8_t>(cur & 0xFF);
    mem_[REG_TCNT1H] = static_cast<uint8_t>((cur >> 8) & 0xFF);
}

void AvrMcu::tick_timer2(uint32_t old_div, uint32_t new_div) {
    uint8_t cs = mem_[REG_TCCR2B] & 0x07;
    uint32_t ticks = 0;
    if (cs == 1) ticks = new_div - old_div;
    else if (cs == 2) ticks = (new_div / 8) - (old_div / 8);
    else if (cs == 3) ticks = (new_div / 32) - (old_div / 32);
    else if (cs == 4) ticks = (new_div / 64) - (old_div / 64);
    else if (cs == 5) ticks = (new_div / 128) - (old_div / 128);
    else if (cs == 6) ticks = (new_div / 256) - (old_div / 256);
    else if (cs == 7) ticks = (new_div / 1024) - (old_div / 1024);
    if (ticks == 0) return;

    uint8_t wgm = static_cast<uint8_t>((mem_[REG_TCCR2A] & 0x03) | ((mem_[REG_TCCR2B] & 0x08) >> 1));
    uint8_t top = (wgm == 2 || wgm == 5 || wgm == 7) ? mem_[REG_OCR2A] : 0xFF;
    uint32_t cur = mem_[REG_TCNT2];

    for (uint32_t t = 0; t < ticks; ++t) {
        if (cur == mem_[REG_OCR2A]) mem_[REG_TIFR2] |= 0x02;
        if (cur == mem_[REG_OCR2B]) mem_[REG_TIFR2] |= 0x04;
        if (cur >= top) {
            cur = 0;
            mem_[REG_TIFR2] |= 0x01;
        } else {
            ++cur;
        }
    }
    mem_[REG_TCNT2] = static_cast<uint8_t>(cur);
}

void AvrMcu::tick_peripherals(uint32_t cycles) {
    uint32_t old_div = prescaler_counter_;
    prescaler_counter_ += cycles;
    tick_timer0(old_div, prescaler_counter_);
    tick_timer1(old_div, prescaler_counter_);
    tick_timer2(old_div, prescaler_counter_);

    if (adc_cycles_remaining_ > 0) {
        adc_cycles_remaining_ -= static_cast<int32_t>(cycles);
        if (adc_cycles_remaining_ <= 0) {
            adc_cycles_remaining_ = 0;
            uint8_t admux = mem_[REG_ADMUX];
            int ch = admux & 0x07;
            double vref = ((admux >> 6) == 0x03) ? 1.1 : 5.0;
            double v = std::clamp(adc_volts_[ch], 0.0, vref);
            uint16_t code = static_cast<uint16_t>(std::lround((v / vref) * 1023.0));
            if (code > 1023) code = 1023;
            if (admux & 0x20) { // ADLAR left-adjusted
                uint16_t left = static_cast<uint16_t>(code << 6);
                mem_[REG_ADCL] = static_cast<uint8_t>(left & 0xFF);
                mem_[REG_ADCH] = static_cast<uint8_t>((left >> 8) & 0xFF);
            } else {
                mem_[REG_ADCL] = static_cast<uint8_t>(code & 0xFF);
                mem_[REG_ADCH] = static_cast<uint8_t>((code >> 8) & 0x03);
            }
            mem_[REG_ADCSRA] &= static_cast<uint8_t>(~0x40); // Clear ADSC
            mem_[REG_ADCSRA] |= 0x10;                        // Set ADIF
        }
    }
}

bool AvrMcu::service_interrupts() {
    if ((sreg() & SREG_I) == 0) return false;

    auto dispatch = [&](uint32_t vector_word) -> bool {
        set_sreg(sreg() & static_cast<uint8_t>(~SREG_I));
        push_pc(pc_);
        pc_ = vector_word;
        return true;
    };

    // ATmega328P vector addresses (word addresses = 2 * vector_index)
    if ((mem_[REG_TIMSK1] & 0x02) && (mem_[REG_TIFR1] & 0x02)) { mem_[REG_TIFR1] &= ~0x02; return dispatch(0x0016); }
    if ((mem_[REG_TIMSK1] & 0x04) && (mem_[REG_TIFR1] & 0x04)) { mem_[REG_TIFR1] &= ~0x04; return dispatch(0x0018); }
    if ((mem_[REG_TIMSK1] & 0x01) && (mem_[REG_TIFR1] & 0x01)) { mem_[REG_TIFR1] &= ~0x01; return dispatch(0x001A); }

    if ((mem_[REG_TIMSK0] & 0x02) && (mem_[REG_TIFR0] & 0x02)) { mem_[REG_TIFR0] &= ~0x02; return dispatch(0x001C); }
    if ((mem_[REG_TIMSK0] & 0x04) && (mem_[REG_TIFR0] & 0x04)) { mem_[REG_TIFR0] &= ~0x04; return dispatch(0x001E); }
    if ((mem_[REG_TIMSK0] & 0x01) && (mem_[REG_TIFR0] & 0x01)) { mem_[REG_TIFR0] &= ~0x01; return dispatch(0x0020); }

    if ((mem_[REG_TIMSK2] & 0x02) && (mem_[REG_TIFR2] & 0x02)) { mem_[REG_TIFR2] &= ~0x02; return dispatch(0x000E); }
    if ((mem_[REG_TIMSK2] & 0x04) && (mem_[REG_TIFR2] & 0x04)) { mem_[REG_TIFR2] &= ~0x04; return dispatch(0x0010); }
    if ((mem_[REG_TIMSK2] & 0x01) && (mem_[REG_TIFR2] & 0x01)) { mem_[REG_TIFR2] &= ~0x01; return dispatch(0x0012); }

    if ((mem_[REG_UCSR0B] & 0x80) && (mem_[REG_UCSR0A] & 0x80)) { return dispatch(0x0024); } // USART RX
    if ((mem_[REG_ADCSRA] & 0x08) && (mem_[REG_ADCSRA] & 0x10)) { mem_[REG_ADCSRA] &= ~0x10; return dispatch(0x002A); }

    return false;
}

void AvrMcu::sample_pin_transitions(uint64_t cycle_stamp, uint32_t cycles_elapsed) {
    std::array<uint8_t, 3> lvl{}, dir{};
    compute_effective_outputs(lvl, dir);

    slice_total_cycles_ += cycles_elapsed;
    for (int p = 0; p < 20; ++p) {
        int port_id = -1, bit = -1;
        map_arduino_pin(p, port_id, bit);
        uint8_t is_out = (dir[port_id] >> bit) & 1u;
        uint8_t val = is_out ? ((lvl[port_id] >> bit) & 1u) : 0;

        if (sensors_[p].mask) sensors_[p].observe(cycle_stamp, is_out != 0, val != 0);
        if (val) slice_high_cycles_[p] += cycles_elapsed;

        if (val != last_observed_pin_level_[p] || is_out != last_observed_pin_dir_[p]) {
            last_observed_pin_level_[p] = val;
            last_observed_pin_dir_[p] = is_out;
            if (pin_events_.size() < EVENT_CAP) {
                pin_events_.push_back(EfPinEvent{
                    cycle_stamp,
                    static_cast<uint8_t>(p),
                    val,
                    is_out,
                    0
                });
            }
        }
    }
}

int32_t AvrMcu::step_cycles(uint32_t cycles) {
    slice_high_cycles_.fill(0);
    slice_total_cycles_ = 0;

    if (!has_firmware_) {
        total_cycles_ += cycles;
        slice_total_cycles_ = cycles;
        return static_cast<int32_t>(cycles);
    }

    uint32_t executed = 0;
    while (executed < cycles) {
        if (service_interrupts()) {
            tick_peripherals(4);
            executed += 4;
            total_cycles_ += 4;
            sample_pin_transitions(total_cycles_, 4);
            continue;
        }
        int32_t c = exec_one_instruction();
        uint32_t uc = static_cast<uint32_t>(std::max(1, c));
        tick_peripherals(uc);
        executed += uc;
        total_cycles_ += uc;
        sample_pin_transitions(total_cycles_, uc);
    }

    return static_cast<int32_t>(executed);
}

} // namespace electroflow::avr
