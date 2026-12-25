/*
    The native side of Sundex.Engine.Audio: a flat C surface over miniaudio, with opaque handles
    and blittable arguments, so the managed side needs no struct layouts.

    miniaudio.h comes from the deps/miniaudio submodule, public domain or MIT-0. Build with
    build/audio-native.sh.

    Threading: nothing here locks except the stream's spinlock and the reverb parameter latch.
    The managed side serialises creating and freeing buffers, buses, voices and streams against
    each other; every setter and getter may run on any thread, as miniaudio's ma_sound calls may.
*/
#define MA_NO_ENCODING
#define MA_NO_GENERATION
#define MA_NO_RESOURCE_MANAGER
#define MINIAUDIO_IMPLEMENTATION
#include "miniaudio.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

#if defined(_WIN32)
#define SUNDEX_API __declspec(dllexport)
#else
#define SUNDEX_API __attribute__((visibility("default")))
#endif

#define SUNDEX_REVERB_LINES 4

/*
    Lightweight, zero-allocation 4-channel Householder FDN stereo reverb with pre-delay and
    1-pole low-pass damping per delay line. Parameters are smoothly interpolated per block.
*/
typedef struct sundex_reverb
{
    ma_node_base base; /* first: compatible with ma_node API */
    ma_uint32 sample_rate;
    float* predelay_buf;
    ma_uint32 predelay_cap;
    ma_uint32 predelay_pos;
    float* delay_buf[SUNDEX_REVERB_LINES];
    ma_uint32 delay_len[SUNDEX_REVERB_LINES];
    ma_uint32 delay_pos[SUNDEX_REVERB_LINES];
    float lp_state[SUNDEX_REVERB_LINES];
    volatile ma_spinlock param_lock;
    float target_room;
    float target_damp;
    float target_wet;
    float target_predelay_ms;
    float cur_room;
    float cur_damp;
    float cur_wet;
    float cur_predelay_ms;
    int initialized;
} sundex_reverb;

typedef struct sundex_device
{
    ma_engine engine; /* first, so the engine pointer miniaudio hands to notifications is this device */
    ma_context context;
    sundex_reverb reverb;
    volatile ma_uint32 suspended;
    char name[MA_MAX_DEVICE_NAME_LENGTH + 1];
} sundex_device;

typedef struct sundex_bus
{
    sundex_device* device;
    ma_sound_group group;
    ma_lpf_node lpf;
    ma_splitter_node splitter;
    double lpf_cutoff;
    float reverb_send;
} sundex_bus;

typedef struct sundex_buffer sundex_buffer;

typedef struct sundex_voice
{
    ma_audio_buffer_ref ref;
    ma_sound sound;
    ma_lpf_node lpf;
    int has_lpf;
    double lpf_cutoff;
    sundex_buffer* owner;
    sundex_bus* bus;
    struct sundex_voice* prev;
    struct sundex_voice* next;
    int once;
} sundex_voice;

struct sundex_buffer
{
    sundex_device* device;
    void* data;
    ma_format format;
    ma_uint32 channels;
    ma_uint32 sample_rate;
    ma_uint64 frames;
    sundex_voice* voices;
};

typedef struct sundex_stream
{
    ma_data_source_base ds; /* first: the data source callbacks get this pointer */
    ma_sound sound;
    float* ring;
    ma_uint64 capacity;
    ma_uint32 channels;
    ma_uint32 sample_rate;
    volatile ma_uint64 written; /* frames ever put; only Put moves it */
    volatile ma_uint64 read;    /* frames ever handed to the mixer; only the audio thread and Flush move it */
    ma_uint64 start;            /* read where the last flush left it */
    ma_int64 base;
    /*
        Taken by the audio thread for its read and by Flush and the position getter. Each holds it
        for a copy of one period at most, so the audio thread spins for microseconds, not a lock's
        worth of scheduling.
    */
    volatile ma_spinlock lock;
} sundex_stream;

static float sundex_clampf(float v, float lo, float hi)
{
    if (v < lo) return lo;
    if (v > hi) return hi;
    return v;
}

static double sundex_clamp_cutoff(double cutoff_hz, ma_uint32 sample_rate)
{
    double max_hz = (double)sample_rate * 0.45;
    if (max_hz < 200.0) max_hz = 200.0;
    if (cutoff_hz < 20.0) return 20.0;
    if (cutoff_hz > max_hz) return max_hz;
    return cutoff_hz;
}

static int sundex_contains(const char* haystack, const char* needle)
{
    size_t length = strlen(needle);
    for (; *haystack != '\0'; haystack++)
    {
        size_t i = 0;
        while (i < length && haystack[i] != '\0' &&
               (haystack[i] | 0x20) == (needle[i] | 0x20))
            i++;
        if (i == length) return 1;
    }
    return 0;
}

static void sundex_on_notification(const ma_device_notification* notification)
{
    sundex_device* device = (sundex_device*)notification->pDevice->pUserData;
    if (notification->type == ma_device_notification_type_unlocked)
        ma_atomic_exchange_32(&device->suspended, 0);
}

static void sundex_reverb_on_process(ma_node* node, const float** frames_in, ma_uint32* frame_count_in,
                                     float** frames_out, ma_uint32* frame_count_out)
{
    sundex_reverb* rev = (sundex_reverb*)node;
    ma_uint32 frames = *frame_count_out;
    const float* in = (frames_in != NULL) ? frames_in[0] : NULL;
    float* out = frames_out[0];
    float target_room, target_damp, target_wet, target_predelay;
    float cur_room, cur_damp, cur_wet, cur_predelay;
    float inv_frames;
    ma_uint32 i;

    (void)frame_count_in;
    if (frames == 0 || out == NULL) return;

    ma_spinlock_lock(&rev->param_lock);
    target_room = rev->target_room;
    target_damp = rev->target_damp;
    target_wet = rev->target_wet;
    target_predelay = rev->target_predelay_ms;
    ma_spinlock_unlock(&rev->param_lock);

    cur_room = rev->cur_room;
    cur_damp = rev->cur_damp;
    cur_wet = rev->cur_wet;
    cur_predelay = rev->cur_predelay_ms;

    if (target_wet <= 1e-5f && cur_wet <= 1e-5f)
    {
        memset(out, 0, (size_t)frames * 2 * sizeof(float));
        rev->cur_room = target_room;
        rev->cur_damp = target_damp;
        rev->cur_wet = 0.0f;
        rev->cur_predelay_ms = target_predelay;
        return;
    }

    inv_frames = 1.0f / (float)frames;

    for (i = 0; i < frames; i++)
    {
        float t = (float)(i + 1) * inv_frames;
        float room = cur_room + (target_room - cur_room) * t;
        float damp = cur_damp + (target_damp - cur_damp) * t;
        float wet = cur_wet + (target_wet - cur_wet) * t;
        float predelay_ms = cur_predelay + (target_predelay - cur_predelay) * t;

        float in_l = in != NULL ? in[i * 2] : 0.0f;
        float in_r = in != NULL ? in[i * 2 + 1] : 0.0f;
        float mono = 0.5f * (in_l + in_r);

        /* Pre-delay ring buffer */
        float pre_out = mono;
        if (rev->predelay_cap > 1)
        {
            ma_uint32 pd_samples = (ma_uint32)(predelay_ms * 0.001f * (float)rev->sample_rate);
            ma_uint32 read_pos;
            if (pd_samples >= rev->predelay_cap) pd_samples = rev->predelay_cap - 1;
            rev->predelay_buf[rev->predelay_pos] = mono;
            read_pos = (rev->predelay_pos + rev->predelay_cap - pd_samples) % rev->predelay_cap;
            pre_out = rev->predelay_buf[read_pos];
            rev->predelay_pos = (rev->predelay_pos + 1) % rev->predelay_cap;
        }

        /* 4-channel Householder FDN with per-line 1-pole low-pass damping */
        float fb = room > 1e-4f ? (0.28f + room * 0.67f) : 0.0f;
        float lp_coeff = 1.0f - sundex_clampf(damp, 0.0f, 0.95f);
        float d[SUNDEX_REVERB_LINES];
        float sum = 0.0f;
        int k;

        for (k = 0; k < SUNDEX_REVERB_LINES; k++)
        {
            float s = rev->delay_buf[k][rev->delay_pos[k]];
            float lp = rev->lp_state[k] + lp_coeff * (s - rev->lp_state[k]);
            if (fabsf(lp) < 1e-20f) lp = 0.0f;
            rev->lp_state[k] = lp;
            d[k] = lp;
            sum += lp;
        }

        /* Householder orthogonal mixing matrix: H = I - 0.5 * 1*1^T */
        {
            float half_sum = 0.5f * sum;
            float inject = pre_out * 0.5f;
            for (k = 0; k < SUNDEX_REVERB_LINES; k++)
            {
                float mixed = (d[k] - half_sum) * fb + ((k & 1) == 0 ? inject : -inject);
                if (fabsf(mixed) < 1e-20f) mixed = 0.0f;
                rev->delay_buf[k][rev->delay_pos[k]] = mixed;
                rev->delay_pos[k]++;
                if (rev->delay_pos[k] >= rev->delay_len[k]) rev->delay_pos[k] = 0;
            }
        }

        out[i * 2] = (d[0] + d[2]) * 0.5f * wet;
        out[i * 2 + 1] = (d[1] + d[3]) * 0.5f * wet;
    }

    rev->cur_room = target_room;
    rev->cur_damp = target_damp;
    rev->cur_wet = target_wet;
    rev->cur_predelay_ms = target_predelay;
}

static ma_node_vtable sundex_reverb_vtable =
{
    sundex_reverb_on_process,
    NULL,
    1,
    1,
    MA_NODE_FLAG_CONTINUOUS_PROCESSING | MA_NODE_FLAG_ALLOW_NULL_INPUT
};

static ma_result sundex_reverb_init(sundex_device* device)
{
    static const ma_uint32 base_primes[SUNDEX_REVERB_LINES] = { 1117, 1361, 1621, 1907 };
    sundex_reverb* rev = &device->reverb;
    ma_uint32 sr = ma_engine_get_sample_rate(&device->engine);
    ma_uint32 channels = ma_engine_get_channels(&device->engine);
    ma_node_config node_config;
    ma_result result;
    int k;

    if (sr == 0) sr = 48000;
    rev->sample_rate = sr;
    rev->predelay_cap = (ma_uint32)((double)sr * 0.16) + 1;
    rev->predelay_buf = (float*)calloc(rev->predelay_cap, sizeof(float));
    if (rev->predelay_buf == NULL) return MA_OUT_OF_MEMORY;

    for (k = 0; k < SUNDEX_REVERB_LINES; k++)
    {
        ma_uint32 len = (ma_uint32)((double)base_primes[k] * (double)sr / 44100.0);
        if (len < 64) len = 64;
        rev->delay_len[k] = len;
        rev->delay_buf[k] = (float*)calloc(len, sizeof(float));
        if (rev->delay_buf[k] == NULL)
        {
            while (k-- > 0)
            {
                free(rev->delay_buf[k]);
                rev->delay_buf[k] = NULL;
            }
            free(rev->predelay_buf);
            rev->predelay_buf = NULL;
            return MA_OUT_OF_MEMORY;
        }
    }

    node_config = ma_node_config_init();
    node_config.vtable = &sundex_reverb_vtable;
    node_config.pInputChannels = &channels;
    node_config.pOutputChannels = &channels;

    result = ma_node_init(ma_engine_get_node_graph(&device->engine), &node_config, NULL, &rev->base);
    if (result != MA_SUCCESS)
    {
        for (k = 0; k < SUNDEX_REVERB_LINES; k++)
        {
            free(rev->delay_buf[k]);
            rev->delay_buf[k] = NULL;
        }
        free(rev->predelay_buf);
        rev->predelay_buf = NULL;
        return result;
    }

    result = ma_node_attach_output_bus(&rev->base, 0, ma_engine_get_endpoint(&device->engine), 0);
    if (result != MA_SUCCESS)
    {
        ma_node_uninit(&rev->base, NULL);
        for (k = 0; k < SUNDEX_REVERB_LINES; k++)
        {
            free(rev->delay_buf[k]);
            rev->delay_buf[k] = NULL;
        }
        free(rev->predelay_buf);
        rev->predelay_buf = NULL;
        return result;
    }

    rev->initialized = 1;
    return MA_SUCCESS;
}

static void sundex_reverb_uninit_node(sundex_reverb* rev)
{
    if (rev->initialized)
    {
        ma_node_uninit(&rev->base, NULL);
        rev->initialized = 0;
    }
}

static void sundex_reverb_free_buffers(sundex_reverb* rev)
{
    int k;
    for (k = 0; k < SUNDEX_REVERB_LINES; k++)
    {
        free(rev->delay_buf[k]);
        rev->delay_buf[k] = NULL;
    }
    free(rev->predelay_buf);
    rev->predelay_buf = NULL;
}

/* backend: 0 for the platform's default list, 1 for miniaudio's null backend (real time, no hardware). */
SUNDEX_API int sundex_device_open(int backend, const char* name, int sample_rate, sundex_device** out)
{
    sundex_device* device;
    ma_backend null_backend = ma_backend_null;
    ma_device_id id;
    ma_device_id* chosen = NULL;
    ma_engine_config config;
    ma_device_info info;
    ma_result result;

    *out = NULL;
    device = (sundex_device*)calloc(1, sizeof(sundex_device));
    if (device == NULL) return MA_OUT_OF_MEMORY;

    result = ma_context_init(backend == 1 ? &null_backend : NULL, backend == 1 ? 1 : 0, NULL, &device->context);
    if (result != MA_SUCCESS)
    {
        free(device);
        return result;
    }

    if (name != NULL && name[0] != '\0')
    {
        ma_device_info* playback;
        ma_uint32 count, i;
        result = ma_context_get_devices(&device->context, &playback, &count, NULL, NULL);
        if (result == MA_SUCCESS)
        {
            for (i = 0; i < count; i++)
            {
                /* the whole name wins over a part of one: "USB Audio" may come after "USB Audio 2" */
                int whole = strcmp(playback[i].name, name) == 0;
                if (whole || (chosen == NULL && sundex_contains(playback[i].name, name)))
                {
                    id = playback[i].id;
                    chosen = &id;
                }
                if (whole) break;
            }
        }

        if (chosen == NULL)
        {
            ma_context_uninit(&device->context);
            free(device);
            return MA_DOES_NOT_EXIST;
        }
    }

    config = ma_engine_config_init();
    config.pContext = &device->context;
    config.pPlaybackDeviceID = chosen;
    config.channels = 2;
    config.sampleRate = (ma_uint32)sample_rate;
    config.notificationCallback = sundex_on_notification;
#if defined(__EMSCRIPTEN__)
    /* the page starts the AudioContext suspended until a gesture unlocks it */
    device->suspended = 1;
#endif

    result = ma_engine_init(&config, &device->engine);
    if (result != MA_SUCCESS)
    {
        ma_context_uninit(&device->context);
        free(device);
        return result;
    }

    result = sundex_reverb_init(device);
    if (result != MA_SUCCESS)
    {
        ma_engine_uninit(&device->engine);
        ma_context_uninit(&device->context);
        free(device);
        return result;
    }

    if (ma_device_get_info(ma_engine_get_device(&device->engine), ma_device_type_playback, &info) == MA_SUCCESS)
        memcpy(device->name, info.name, sizeof(device->name) - 1);

    *out = device;
    return MA_SUCCESS;
}

/*
    Writes the names of the outputs there are now, each ending in a newline, and a terminating zero.
    Names past the buffer's size are left out whole.
*/
SUNDEX_API int sundex_outputs(int backend, char* names, int size)
{
    ma_backend null_backend = ma_backend_null;
    ma_context context;
    ma_device_info* playback;
    ma_uint32 count, i;
    size_t used = 0;
    ma_result result;

    names[0] = '\0';
    result = ma_context_init(backend == 1 ? &null_backend : NULL, backend == 1 ? 1 : 0, NULL, &context);
    if (result != MA_SUCCESS) return result;

    result = ma_context_get_devices(&context, &playback, &count, NULL, NULL);
    for (i = 0; result == MA_SUCCESS && i < count; i++)
    {
        size_t length = strlen(playback[i].name);
        if (used + length + 2 > (size_t)size) break;
        memcpy(names + used, playback[i].name, length);
        used += length;
        names[used++] = '\n';
        names[used] = '\0';
    }

    ma_context_uninit(&context);
    return result;
}

SUNDEX_API void sundex_device_close(sundex_device* device)
{
    ma_engine_stop(&device->engine);
    sundex_reverb_uninit_node(&device->reverb);
    ma_engine_uninit(&device->engine);
    sundex_reverb_free_buffers(&device->reverb);
    ma_context_uninit(&device->context);
    free(device);
}

SUNDEX_API const char* sundex_device_name(sundex_device* device)
{
    return device->name;
}

SUNDEX_API int sundex_device_sample_rate(sundex_device* device)
{
    return (int)ma_engine_get_sample_rate(&device->engine);
}

/*
    An estimate of what the device buffers past the mixer. Most backends keep their whole buffer of
    periods full. PulseAudio keeps its target length (tlength) filled, and miniaudio reports that
    as one period of a larger maxlength.
*/
SUNDEX_API double sundex_device_latency(sundex_device* device)
{
    ma_device* output = ma_engine_get_device(&device->engine);
    ma_uint32 periods;
    if (output == NULL || output->playback.internalSampleRate == 0) return 0;
    periods = output->pContext->backend == ma_backend_pulseaudio ? 1 : output->playback.internalPeriods;
    return (double)output->playback.internalPeriodSizeInFrames * periods / output->playback.internalSampleRate;
}

SUNDEX_API int sundex_device_suspended(sundex_device* device)
{
#if defined(__EMSCRIPTEN__)
    /* the AudioContext says, whether a gesture or an autoplay policy let it run */
    ma_device* output = ma_engine_get_device(&device->engine);
    int running = EM_ASM_INT({
        var device = window.miniaudio && miniaudio.get_device_by_index($0);
        return device && device.webaudio && device.webaudio.state === 'running' ? 1 : 0;
    }, output->webaudio.deviceIndex);
    return !running;
#else
    return (int)ma_atomic_load_32(&device->suspended);
#endif
}

/* Stops the output, such as while the app is in the background, or starts it again where it was. */
SUNDEX_API void sundex_device_set_paused(sundex_device* device, int paused)
{
    if (paused) ma_engine_stop(&device->engine);
    else ma_engine_start(&device->engine);
}

SUNDEX_API void sundex_device_set_volume(sundex_device* device, float volume)
{
    ma_engine_set_volume(&device->engine, volume);
}

SUNDEX_API void sundex_device_set_listener(sundex_device* device, ma_uint32 index,
                                           float px, float py, float pz,
                                           float fx, float fy, float fz,
                                           float ux, float uy, float uz,
                                           float vx, float vy, float vz)
{
    ma_engine_listener_set_position(&device->engine, index, px, py, pz);
    ma_engine_listener_set_direction(&device->engine, index, fx, fy, fz);
    ma_engine_listener_set_world_up(&device->engine, index, ux, uy, uz);
    ma_engine_listener_set_velocity(&device->engine, index, vx, vy, vz);
}

SUNDEX_API void sundex_device_set_listener_cone(sundex_device* device, ma_uint32 index,
                                                float inner_rad, float outer_rad, float outer_gain)
{
    ma_engine_listener_set_cone(&device->engine, index, inner_rad, outer_rad, outer_gain);
}

SUNDEX_API void sundex_device_set_reverb(sundex_device* device, float room_size, float damping,
                                         float wet_level, float predelay_ms)
{
    sundex_reverb* rev = &device->reverb;
    ma_spinlock_lock(&rev->param_lock);
    rev->target_room = sundex_clampf(room_size, 0.0f, 1.0f);
    rev->target_damp = sundex_clampf(damping, 0.0f, 1.0f);
    rev->target_wet = sundex_clampf(wet_level, 0.0f, 1.0f);
    rev->target_predelay_ms = sundex_clampf(predelay_ms, 0.0f, 150.0f);
    ma_spinlock_unlock(&rev->param_lock);
}

/* Sound buses: ma_sound_group -> ma_lpf_node -> ma_splitter_node (0 -> parent/endpoint, 1 -> shared reverb). */
SUNDEX_API int sundex_bus_create(sundex_device* device, sundex_bus* parent, sundex_bus** out)
{
    sundex_bus* bus;
    ma_node_graph* graph = ma_engine_get_node_graph(&device->engine);
    ma_uint32 channels = ma_engine_get_channels(&device->engine);
    ma_uint32 sample_rate = ma_engine_get_sample_rate(&device->engine);
    ma_lpf_node_config lpf_cfg;
    ma_splitter_node_config split_cfg;
    ma_node* dest;
    ma_result result;

    *out = NULL;
    bus = (sundex_bus*)calloc(1, sizeof(sundex_bus));
    if (bus == NULL) return MA_OUT_OF_MEMORY;

    bus->device = device;
    bus->lpf_cutoff = sundex_clamp_cutoff(20000.0, sample_rate);
    bus->reverb_send = 0.0f;

    result = ma_sound_group_init(&device->engine, MA_SOUND_FLAG_NO_SPATIALIZATION,
                                 parent != NULL ? &parent->group : NULL, &bus->group);
    if (result != MA_SUCCESS)
    {
        free(bus);
        return result;
    }

    lpf_cfg = ma_lpf_node_config_init(channels, sample_rate, bus->lpf_cutoff, 2);
    result = ma_lpf_node_init(graph, &lpf_cfg, NULL, &bus->lpf);
    if (result != MA_SUCCESS)
    {
        ma_sound_group_uninit(&bus->group);
        free(bus);
        return result;
    }

    split_cfg = ma_splitter_node_config_init(channels);
    split_cfg.outputBusCount = 2;
    result = ma_splitter_node_init(graph, &split_cfg, NULL, &bus->splitter);
    if (result != MA_SUCCESS)
    {
        ma_lpf_node_uninit(&bus->lpf, NULL);
        ma_sound_group_uninit(&bus->group);
        free(bus);
        return result;
    }

    dest = parent != NULL ? (ma_node*)&parent->group : ma_engine_get_endpoint(&device->engine);
    ma_node_attach_output_bus(&bus->group, 0, &bus->lpf, 0);
    ma_node_attach_output_bus(&bus->lpf, 0, &bus->splitter, 0);
    ma_node_attach_output_bus(&bus->splitter, 0, dest, 0);
    ma_node_attach_output_bus(&bus->splitter, 1, &device->reverb.base, 0);
    ma_node_set_output_bus_volume(&bus->splitter, 0, 1.0f);
    ma_node_set_output_bus_volume(&bus->splitter, 1, 0.0f);

    *out = bus;
    return MA_SUCCESS;
}

SUNDEX_API void sundex_bus_free(sundex_bus* bus)
{
    ma_sound_group_uninit(&bus->group);
    ma_lpf_node_uninit(&bus->lpf, NULL);
    ma_splitter_node_uninit(&bus->splitter, NULL);
    free(bus);
}

SUNDEX_API void sundex_bus_set_volume(sundex_bus* bus, float volume)
{
    ma_sound_group_set_volume(&bus->group, volume);
}

SUNDEX_API void sundex_bus_set_lowpass(sundex_bus* bus, float cutoff_hz)
{
    ma_uint32 sr = ma_engine_get_sample_rate(&bus->device->engine);
    ma_uint32 ch = ma_engine_get_channels(&bus->device->engine);
    double clamped = sundex_clamp_cutoff((double)cutoff_hz, sr);
    ma_lpf_config cfg;
    if (fabs(clamped - bus->lpf_cutoff) < 0.5) return;
    bus->lpf_cutoff = clamped;
    cfg = ma_lpf_config_init(ma_format_f32, ch, sr, clamped, 2);
    ma_lpf_node_reinit(&cfg, &bus->lpf);
}

SUNDEX_API void sundex_bus_set_reverb_send(sundex_bus* bus, float wet_gain)
{
    float clamped = sundex_clampf(wet_gain, 0.0f, 2.0f);
    bus->reverb_send = clamped;
    ma_node_set_output_bus_volume(&bus->splitter, 1, clamped);
}

static ma_uint32 sundex_bytes_per_frame(ma_format format, ma_uint32 channels)
{
    return ma_get_bytes_per_sample(format) * channels;
}

/* format: 1 u8, 2 s16, 5 f32 - miniaudio's own ma_format values. */
SUNDEX_API int sundex_buffer_create(sundex_device* device, const void* samples, int format, int channels,
                                    int sample_rate, long long frames, sundex_buffer** out)
{
    sundex_buffer* buffer;
    size_t size = (size_t)frames * sundex_bytes_per_frame((ma_format)format, (ma_uint32)channels);

    *out = NULL;
    buffer = (sundex_buffer*)calloc(1, sizeof(sundex_buffer));
    if (buffer == NULL) return MA_OUT_OF_MEMORY;

    buffer->data = malloc(size > 0 ? size : 1);
    if (buffer->data == NULL)
    {
        free(buffer);
        return MA_OUT_OF_MEMORY;
    }

    memcpy(buffer->data, samples, size);
    buffer->device = device;
    buffer->format = (ma_format)format;
    buffer->channels = (ma_uint32)channels;
    buffer->sample_rate = (ma_uint32)sample_rate;
    buffer->frames = (ma_uint64)frames;
    *out = buffer;
    return MA_SUCCESS;
}

static void sundex_voice_unlink_free(sundex_voice* voice)
{
    sundex_buffer* buffer = voice->owner;
    ma_sound_uninit(&voice->sound);
    if (voice->has_lpf) ma_lpf_node_uninit(&voice->lpf, NULL);
    ma_audio_buffer_ref_uninit(&voice->ref);
    if (voice->prev != NULL) voice->prev->next = voice->next;
    else buffer->voices = voice->next;
    if (voice->next != NULL) voice->next->prev = voice->prev;
    free(voice);
}

static int sundex_voice_new_ex(sundex_buffer* buffer, sundex_bus* bus, int spatial, int once, sundex_voice** out)
{
    sundex_voice* voice;
    ma_engine* engine = &buffer->device->engine;
    ma_uint32 channels = ma_engine_get_channels(engine);
    ma_uint32 sr = ma_engine_get_sample_rate(engine);
    ma_lpf_node_config lpf_cfg;
    ma_sound_config sound_cfg;
    ma_node* dest;
    ma_result result;

    *out = NULL;
    voice = (sundex_voice*)calloc(1, sizeof(sundex_voice));
    if (voice == NULL) return MA_OUT_OF_MEMORY;

    result = ma_audio_buffer_ref_init(buffer->format, buffer->channels, buffer->data, buffer->frames, &voice->ref);
    if (result != MA_SUCCESS)
    {
        free(voice);
        return result;
    }

    /* read by ma_sound_init_ex, which resamples from it to the engine's rate */
    voice->ref.sampleRate = buffer->sample_rate;
    voice->lpf_cutoff = sundex_clamp_cutoff(20000.0, sr);

    lpf_cfg = ma_lpf_node_config_init(channels, sr, voice->lpf_cutoff, 2);
    result = ma_lpf_node_init(ma_engine_get_node_graph(engine), &lpf_cfg, NULL, &voice->lpf);
    if (result != MA_SUCCESS)
    {
        ma_audio_buffer_ref_uninit(&voice->ref);
        free(voice);
        return result;
    }
    voice->has_lpf = 1;

    dest = bus != NULL ? (ma_node*)&bus->group : ma_engine_get_endpoint(engine);
    ma_node_attach_output_bus(&voice->lpf, 0, dest, 0);

    sound_cfg = ma_sound_config_init_2(engine);
    sound_cfg.pDataSource = &voice->ref;
    sound_cfg.flags = spatial ? 0 : MA_SOUND_FLAG_NO_SPATIALIZATION;
    sound_cfg.pInitialAttachment = (ma_node*)&voice->lpf;
    sound_cfg.initialAttachmentInputBusIndex = 0;

    result = ma_sound_init_ex(engine, &sound_cfg, &voice->sound);
    if (result != MA_SUCCESS)
    {
        ma_lpf_node_uninit(&voice->lpf, NULL);
        ma_audio_buffer_ref_uninit(&voice->ref);
        free(voice);
        return result;
    }

    voice->owner = buffer;
    voice->bus = bus;
    voice->once = once;
    voice->next = buffer->voices;
    if (buffer->voices != NULL) buffer->voices->prev = voice;
    buffer->voices = voice;
    *out = voice;
    return MA_SUCCESS;
}

static void sundex_reclaim_one_shots(sundex_buffer* buffer)
{
    sundex_voice* voice = buffer->voices;
    while (voice != NULL)
    {
        sundex_voice* next = voice->next;
        if (voice->once && ma_sound_at_end(&voice->sound)) sundex_voice_unlink_free(voice);
        voice = next;
    }
}

/* Frees every voice on the buffer, then the buffer. */
SUNDEX_API void sundex_buffer_free(sundex_buffer* buffer)
{
    while (buffer->voices != NULL) sundex_voice_unlink_free(buffer->voices);
    free(buffer->data);
    free(buffer);
}

/* Fire and forget. Finished one-shots are freed here, on the next call, never on the audio thread. */
SUNDEX_API int sundex_buffer_play_once(sundex_buffer* buffer, float volume, float pan)
{
    sundex_voice* voice;
    ma_result result;

    sundex_reclaim_one_shots(buffer);

    result = sundex_voice_new_ex(buffer, NULL, 0, 1, &voice);
    if (result != MA_SUCCESS) return result;

    ma_sound_set_volume(&voice->sound, volume);
    ma_sound_set_pan(&voice->sound, pan);
    return ma_sound_start(&voice->sound);
}

SUNDEX_API int sundex_buffer_play_once_3d(sundex_buffer* buffer, sundex_bus* bus, float volume, float pitch,
                                          float px, float py, float pz, float min_dist, float max_dist,
                                          float rolloff, float lpf_cutoff_hz)
{
    sundex_voice* voice;
    ma_result result;

    sundex_reclaim_one_shots(buffer);

    result = sundex_voice_new_ex(buffer, bus, 1, 1, &voice);
    if (result != MA_SUCCESS) return result;

    ma_sound_set_volume(&voice->sound, volume);
    ma_sound_set_pitch(&voice->sound, pitch > 0.0f ? pitch : 1.0f);
    ma_sound_set_position(&voice->sound, px, py, pz);
    ma_sound_set_attenuation_model(&voice->sound, ma_attenuation_model_inverse);
    ma_sound_set_min_distance(&voice->sound, min_dist);
    ma_sound_set_max_distance(&voice->sound, max_dist);
    ma_sound_set_rolloff(&voice->sound, rolloff);

    if (lpf_cutoff_hz > 0.0f && lpf_cutoff_hz < 19999.0f)
    {
        ma_uint32 sr = ma_engine_get_sample_rate(&buffer->device->engine);
        ma_uint32 ch = ma_engine_get_channels(&buffer->device->engine);
        double clamped = sundex_clamp_cutoff((double)lpf_cutoff_hz, sr);
        ma_lpf_config cfg = ma_lpf_config_init(ma_format_f32, ch, sr, clamped, 2);
        voice->lpf_cutoff = clamped;
        ma_lpf_node_reinit(&cfg, &voice->lpf);
    }

    return ma_sound_start(&voice->sound);
}

/* Starts stopped at frame 0. */
SUNDEX_API int sundex_voice_create(sundex_buffer* buffer, sundex_voice** out)
{
    return sundex_voice_new_ex(buffer, NULL, 0, 0, out);
}

SUNDEX_API int sundex_voice_create_ex(sundex_buffer* buffer, sundex_bus* bus, int spatial, sundex_voice** out)
{
    return sundex_voice_new_ex(buffer, bus, spatial, 0, out);
}

SUNDEX_API void sundex_voice_free(sundex_voice* voice)
{
    sundex_voice_unlink_free(voice);
}

SUNDEX_API long long sundex_voice_position(sundex_voice* voice)
{
    ma_uint64 cursor = 0;
    ma_sound_get_cursor_in_pcm_frames(&voice->sound, &cursor);
    return (long long)cursor;
}

SUNDEX_API void sundex_voice_seek(sundex_voice* voice, long long frame)
{
    ma_sound_seek_to_pcm_frame(&voice->sound, (ma_uint64)frame);
}

SUNDEX_API void sundex_voice_set_paused(sundex_voice* voice, int paused)
{
    if (paused) ma_sound_stop(&voice->sound);
    else ma_sound_start(&voice->sound);
}

SUNDEX_API void sundex_voice_set_volume(sundex_voice* voice, float volume)
{
    ma_sound_set_volume(&voice->sound, volume);
}

SUNDEX_API void sundex_voice_set_pan(sundex_voice* voice, float pan)
{
    ma_sound_set_pan(&voice->sound, pan);
}

SUNDEX_API void sundex_voice_set_looping(sundex_voice* voice, int looping)
{
    ma_sound_set_looping(&voice->sound, looping ? MA_TRUE : MA_FALSE);
}

SUNDEX_API void sundex_voice_set_pitch(sundex_voice* voice, float pitch)
{
    ma_sound_set_pitch(&voice->sound, pitch);
}

SUNDEX_API int sundex_voice_is_playing(sundex_voice* voice)
{
    return ma_sound_is_playing(&voice->sound) ? 1 : 0;
}

SUNDEX_API int sundex_voice_at_end(sundex_voice* voice)
{
    return ma_sound_at_end(&voice->sound) ? 1 : 0;
}

SUNDEX_API void sundex_voice_set_spatial(sundex_voice* voice, int enabled)
{
    ma_sound_set_spatialization_enabled(&voice->sound, enabled ? MA_TRUE : MA_FALSE);
}

SUNDEX_API void sundex_voice_set_position(sundex_voice* voice, float x, float y, float z)
{
    ma_sound_set_position(&voice->sound, x, y, z);
}

SUNDEX_API void sundex_voice_set_velocity(sundex_voice* voice, float x, float y, float z)
{
    ma_sound_set_velocity(&voice->sound, x, y, z);
}

SUNDEX_API void sundex_voice_set_direction(sundex_voice* voice, float x, float y, float z)
{
    ma_sound_set_direction(&voice->sound, x, y, z);
}

SUNDEX_API void sundex_voice_set_attenuation(sundex_voice* voice, int model, float min_dist, float max_dist,
                                             float rolloff, float doppler_factor)
{
    ma_attenuation_model ma_model = ma_attenuation_model_inverse;
    switch (model)
    {
        case 0: ma_model = ma_attenuation_model_none; break;
        case 1: ma_model = ma_attenuation_model_inverse; break;
        case 2: ma_model = ma_attenuation_model_linear; break;
        case 3: ma_model = ma_attenuation_model_exponential; break;
        default: ma_model = ma_attenuation_model_inverse; break;
    }
    ma_sound_set_attenuation_model(&voice->sound, ma_model);
    ma_sound_set_min_distance(&voice->sound, min_dist);
    ma_sound_set_max_distance(&voice->sound, max_dist);
    ma_sound_set_rolloff(&voice->sound, rolloff);
    ma_sound_set_doppler_factor(&voice->sound, doppler_factor);
}

SUNDEX_API void sundex_voice_set_cone(sundex_voice* voice, float inner_rad, float outer_rad, float outer_gain)
{
    ma_sound_set_cone(&voice->sound, inner_rad, outer_rad, outer_gain);
}

SUNDEX_API void sundex_voice_set_lowpass(sundex_voice* voice, float cutoff_hz)
{
    ma_uint32 sr;
    ma_uint32 ch;
    double clamped;
    ma_lpf_config cfg;
    if (!voice->has_lpf) return;
    sr = ma_engine_get_sample_rate(&voice->owner->device->engine);
    ch = ma_engine_get_channels(&voice->owner->device->engine);
    clamped = sundex_clamp_cutoff((double)cutoff_hz, sr);
    if (fabs(clamped - voice->lpf_cutoff) < 0.5) return;
    voice->lpf_cutoff = clamped;
    cfg = ma_lpf_config_init(ma_format_f32, ch, sr, clamped, 2);
    ma_lpf_node_reinit(&cfg, &voice->lpf);
}

/*
    Decodes an encoded audio file in memory (WAV, FLAC, MP3, or Vorbis if compiled with stb_vorbis)
    into interleaved float32 PCM. Pass 0 for target_channels or target_sample_rate to keep the
    source's values. Free out_samples with sundex_decode_free.
*/
SUNDEX_API int sundex_decode_memory(const void* data, long long size, int target_channels, int target_sample_rate,
                                    int* out_channels, int* out_sample_rate, long long* out_frames,
                                    float** out_samples)
{
    ma_decoder_config config;
    ma_uint64 frames = 0;
    void* pcm = NULL;
    ma_result result;

    if (out_channels != NULL) *out_channels = 0;
    if (out_sample_rate != NULL) *out_sample_rate = 0;
    if (out_frames != NULL) *out_frames = 0;
    if (out_samples != NULL) *out_samples = NULL;

    if (data == NULL || size <= 0 || out_samples == NULL) return MA_INVALID_ARGS;

    config = ma_decoder_config_init(ma_format_f32,
                                    target_channels > 0 ? (ma_uint32)target_channels : 0,
                                    target_sample_rate > 0 ? (ma_uint32)target_sample_rate : 0);

    result = ma_decode_memory(data, (size_t)size, &config, &frames, &pcm);
    if (result != MA_SUCCESS) return result;

    if (out_channels != NULL) *out_channels = (int)config.channels;
    if (out_sample_rate != NULL) *out_sample_rate = (int)config.sampleRate;
    if (out_frames != NULL) *out_frames = (long long)frames;
    *out_samples = (float*)pcm;
    return MA_SUCCESS;
}

SUNDEX_API void sundex_decode_free(float* samples)
{
    if (samples != NULL) ma_free(samples, NULL);
}

/*
    The push stream's data source. It never reports an end: when the queue runs dry it hands the
    mixer silence without moving the read position, so the playhead stalls on the last frame put
    and plays on from there with the next put, as BASS's push streams did.
*/
static ma_result sundex_stream_on_read(ma_data_source* source, void* out, ma_uint64 frame_count, ma_uint64* frames_read)
{
    sundex_stream* stream = (sundex_stream*)source;
    float* frames = (float*)out;
    ma_uint64 read, available, count, at, first;

    ma_spinlock_lock(&stream->lock);
    read = stream->read;
    available = ma_atomic_load_64(&stream->written) - read;
    count = available < frame_count ? available : frame_count;
    at = read % stream->capacity;
    first = stream->capacity - at < count ? stream->capacity - at : count;

    memcpy(frames, stream->ring + at * stream->channels, (size_t)(first * stream->channels * sizeof(float)));
    memcpy(frames + first * stream->channels, stream->ring,
           (size_t)((count - first) * stream->channels * sizeof(float)));
    ma_atomic_store_64(&stream->read, read + count);
    ma_spinlock_unlock(&stream->lock);

    memset(frames + count * stream->channels, 0, (size_t)((frame_count - count) * stream->channels * sizeof(float)));
    *frames_read = frame_count;
    return MA_SUCCESS;
}

static ma_result sundex_stream_on_seek(ma_data_source* source, ma_uint64 frame)
{
    (void)source;
    (void)frame;
    return MA_NOT_IMPLEMENTED;
}

static ma_result sundex_stream_on_format(ma_data_source* source, ma_format* format, ma_uint32* channels,
                                         ma_uint32* sample_rate, ma_channel* channel_map, size_t channel_map_cap)
{
    sundex_stream* stream = (sundex_stream*)source;
    *format = ma_format_f32;
    *channels = stream->channels;
    *sample_rate = stream->sample_rate;
    if (channel_map != NULL)
        ma_channel_map_init_standard(ma_standard_channel_map_default, channel_map, channel_map_cap, stream->channels);
    return MA_SUCCESS;
}

static ma_data_source_vtable sundex_stream_vtable =
{
    sundex_stream_on_read,
    sundex_stream_on_seek,
    sundex_stream_on_format,
    NULL,
    NULL,
    NULL,
    0
};

/* Starts stopped and empty. */
SUNDEX_API int sundex_stream_create(sundex_device* device, int sample_rate, int channels, long long capacity,
                                    sundex_stream** out)
{
    sundex_stream* stream;
    ma_data_source_config config;
    ma_result result;

    *out = NULL;
    if (capacity <= 0 || channels <= 0) return MA_INVALID_ARGS;
    stream = (sundex_stream*)calloc(1, sizeof(sundex_stream));
    if (stream == NULL) return MA_OUT_OF_MEMORY;

    stream->ring = (float*)malloc((size_t)capacity * (size_t)channels * sizeof(float));
    if (stream->ring == NULL)
    {
        free(stream);
        return MA_OUT_OF_MEMORY;
    }

    stream->capacity = (ma_uint64)capacity;
    stream->channels = (ma_uint32)channels;
    stream->sample_rate = (ma_uint32)sample_rate;

    config = ma_data_source_config_init();
    config.vtable = &sundex_stream_vtable;
    result = ma_data_source_init(&config, &stream->ds);
    if (result == MA_SUCCESS)
        result = ma_sound_init_from_data_source(&device->engine, &stream->ds, MA_SOUND_FLAG_NO_SPATIALIZATION, NULL,
                                                &stream->sound);
    if (result != MA_SUCCESS)
    {
        ma_data_source_uninit(&stream->ds);
        free(stream->ring);
        free(stream);
        return result;
    }

    *out = stream;
    return MA_SUCCESS;
}

SUNDEX_API void sundex_stream_free(sundex_stream* stream)
{
    ma_sound_uninit(&stream->sound);
    ma_data_source_uninit(&stream->ds);
    free(stream->ring);
    free(stream);
}

/* Queues whole frames after everything put so far. Returns the frames that fitted. */
SUNDEX_API long long sundex_stream_put(sundex_stream* stream, const float* interleaved, long long frames)
{
    ma_uint64 written = ma_atomic_load_64(&stream->written);
    ma_uint64 space = stream->capacity - (written - ma_atomic_load_64(&stream->read));
    ma_uint64 count = (ma_uint64)frames < space ? (ma_uint64)frames : space;
    ma_uint64 at = written % stream->capacity;
    ma_uint64 first = stream->capacity - at < count ? stream->capacity - at : count;

    memcpy(stream->ring + at * stream->channels, interleaved, (size_t)(first * stream->channels * sizeof(float)));
    memcpy(stream->ring, interleaved + first * stream->channels,
           (size_t)((count - first) * stream->channels * sizeof(float)));
    /* publish the frames only once they are in the ring */
    ma_atomic_store_64(&stream->written, written + count);
    return (long long)count;
}

SUNDEX_API long long sundex_stream_queued(sundex_stream* stream)
{
    return (long long)(ma_atomic_load_64(&stream->written) - ma_atomic_load_64(&stream->read));
}

SUNDEX_API long long sundex_stream_played(sundex_stream* stream)
{
    long long played;
    ma_spinlock_lock(&stream->lock);
    played = stream->base + (long long)(stream->read - stream->start);
    ma_spinlock_unlock(&stream->lock);
    return played;
}

/* Drops everything not played yet and restarts the playhead at base. Must not overlap a put. */
SUNDEX_API void sundex_stream_flush(sundex_stream* stream, long long base)
{
    ma_spinlock_lock(&stream->lock);
    stream->start = ma_atomic_load_64(&stream->written);
    ma_atomic_store_64(&stream->read, stream->start);
    stream->base = base;
    ma_spinlock_unlock(&stream->lock);
}

SUNDEX_API void sundex_stream_set_paused(sundex_stream* stream, int paused)
{
    if (paused) ma_sound_stop(&stream->sound);
    else ma_sound_start(&stream->sound);
}

SUNDEX_API void sundex_stream_set_volume(sundex_stream* stream, float volume)
{
    ma_sound_set_volume(&stream->sound, volume);
}

/* Resamples: 2 plays twice as fast and an octave up. */
SUNDEX_API void sundex_stream_set_rate(sundex_stream* stream, float rate)
{
    ma_sound_set_pitch(&stream->sound, rate);
}
