#ifndef _GNU_SOURCE
#define _GNU_SOURCE /* RTLD_DEFAULT */
#endif
#include "video.h"

#include <dlfcn.h>

#include <string.h>
#include <syslog.h>

#include "common.h"
#include "substream.h"
#include "tracks.h"
#include "vdo-channel.h"
#include "vdo-error.h"
#include "vdo-map.h"
#include "vdo-stream.h"
#include "vdo-types.h"
#include "videoenc.h"

static VdoStream* stream    = NULL; /* owned by the capture thread */
static GThread* thread      = NULL;
static gint running         = 0;
static gint failed          = 0;
static gint want_reopen     = 0; /* settings changed: capture thread reopens the stream */
static gint want_keyframe   = 0; /* a live client wants a keyframe now */
static gint write_gap       = 0; /* frames were dropped before the writer: finish the segment, resume at a keyframe */
static GThread* writer_thread = NULL;
static GAsyncQueue* write_queue = NULL; /* frame references for the writer thread */
#define WRITE_QUEUE_MAX 450             /* 30 s at 15 fps; past this the card is stuck and frames are dropped */
static GMainLoop* main_loop = NULL;
static GMutex config_lock;
static VideoConfig config;

static GMutex stats_lock;
static VideoStats stats;
static gint64 window_start = 0;
static guint64 window_bytes = 0;

/* Stream formats by generation (slot gen % FORMAT_SLOTS), under stats_lock. A generation starts when the encoder
 * reopens with another codec, size or frame rate. Frames carry their generation, so neither the writer nor a live
 * client mixes formats; the history covers frames still queued for the card from earlier generations. */
#define FORMAT_SLOTS 8
static ErsHeader formats[FORMAT_SLOTS];
static guint32 format_gen  = 0;
static guint32 capture_gen = 0; /* the capture thread's copy of format_gen */

/* The camera's full resolution in its native aspect ratio (follows the sensor's capture mode). */
static gboolean native_resolution(guint* width, guint* height) {
    GError* error   = NULL;
    gboolean found  = FALSE;
    VdoChannel* ch  = vdo_channel_get(1, &error);
    if (!ch) {
        syslog(LOG_WARNING, "Cannot query video channel 1: %s", error ? error->message : "unknown error");
        g_clear_error(&error);
        return FALSE;
    }
    VdoMap* filter = vdo_map_new();
    vdo_map_set_string(filter, "aspect_ratio", "native");
    vdo_map_set_string(filter, "select", "max");
    VdoResolutionSet* set = vdo_channel_get_resolutions(ch, filter, &error);
    if (set && set->count > 0) {
        *width  = set->resolutions[0].width;
        *height = set->resolutions[0].height;
        found   = TRUE;
    } else {
        syslog(LOG_WARNING, "Cannot read native resolutions: %s", error ? error->message : "none listed");
        g_clear_error(&error);
    }
    g_free(set);
    g_object_unref(filter);
    g_object_unref(ch);
    return found;
}

gboolean video_resolution_below(guint64 max_pixels, guint* width, guint* height) {
    GError* error  = NULL;
    gboolean found = FALSE;
    VdoChannel* ch = vdo_channel_get(1, &error);
    if (!ch) {
        g_clear_error(&error);
        return FALSE;
    }
    VdoMap* filter = vdo_map_new();
    vdo_map_set_string(filter, "aspect_ratio", "native");
    vdo_map_set_string(filter, "select", "all");
    VdoResolutionSet* set = vdo_channel_get_resolutions(ch, filter, &error);
    guint64 best          = 0;
    for (gsize i = 0; set && i < set->count; i++) {
        guint64 px = (guint64)set->resolutions[i].width * set->resolutions[i].height;
        if (px < max_pixels && px > best) {
            best    = px;
            *width  = set->resolutions[i].width;
            *height = set->resolutions[i].height;
            found   = TRUE;
        }
    }
    g_clear_error(&error);
    g_free(set);
    g_object_unref(filter);
    g_object_unref(ch);
    return found;
}

gboolean video_native_resolution(guint* width, guint* height) {
    return native_resolution(width, height);
}

void video_append_resolutions(GString* json) {
    GError* error  = NULL;
    VdoChannel* ch = vdo_channel_get(1, &error);
    g_string_append_c(json, '[');
    if (ch) {
        VdoMap* filter = vdo_map_new();
        vdo_map_set_string(filter, "select", "all");
        VdoResolutionSet* set = vdo_channel_get_resolutions(ch, filter, &error);
        for (gsize i = 0; set && i < set->count; i++)
            g_string_append_printf(json, "%s\"%ux%u\"", i ? "," : "", set->resolutions[i].width, set->resolutions[i].height);
        g_free(set);
        g_object_unref(filter);
        g_object_unref(ch);
    }
    g_clear_error(&error);
    g_string_append_c(json, ']');
}

VdoStream* video_create_stream(const VideoConfig* cfg, gboolean with_rate_settings, GError** error) {
    VdoMap* settings = vdo_map_new();
    vdo_map_set_uint32(settings,
                       "format",
                       cfg->codec == ERS_CODEC_AV1    ? VDO_FORMAT_AV1
                       : cfg->codec == ERS_CODEC_H265 ? VDO_FORMAT_H265
                                                      : VDO_FORMAT_H264);
    guint width = cfg->width, height = cfg->height;
    if ((width == 0 || height == 0) && !native_resolution(&width, &height))
        width = height = 0; /* let the camera pick its default */
    if (width > 0 && height > 0) {
        VdoPair32u resolution = {.w = width, .h = height};
        vdo_map_set_pair32u(settings, "resolution", resolution);
    }
    if (with_rate_settings) {
        vdo_map_set_double(settings, "framerate", cfg->fps);
        vdo_map_set_uint32(settings, "gop_length", cfg->gop);
        vdo_map_set_uint32(settings, "zip.strength", cfg->zip_strength);
        vdo_map_set_uint32(settings, "zip.fps_mode", 0); /* keep the frame rate fixed */
        vdo_map_set_uint32(settings, "zip.gop_mode", cfg->dynamic_gop ? 1 : 0);
        if (cfg->dynamic_gop)
            vdo_map_set_uint32(settings, "zip.max_gop_length", cfg->max_gop);
        vdo_map_set_uint32(settings, "rc.mode", cfg->rc_mode);
        if (cfg->rc_mode == VDO_RATE_CONTROL_MODE_MBR && cfg->bitrate_kbps)
            vdo_map_set_uint32(settings, "bitrate", cfg->bitrate_kbps * 1000u);
        if (cfg->rc_mode == VDO_RATE_CONTROL_MODE_ABR && cfg->bitrate_kbps)
            vdo_map_set_uint32(settings, "abr.target_bitrate", cfg->bitrate_kbps * 1000u);
        vdo_map_set_uint32(settings, "compression", cfg->compression);
        if (cfg->codec == ERS_CODEC_H264)
            vdo_map_set_uint32(settings, "h264.profile", cfg->h264_profile);
    }
    VdoStream* s = vdo_stream_new(settings, NULL, error);
    g_object_unref(settings);
    return s;
}

void video_get_config(VideoConfig* out) {
    g_mutex_lock(&config_lock);
    *out = config;
    g_mutex_unlock(&config_lock);
}

gboolean video_set_config(const VideoConfig* cfg) {
    g_mutex_lock(&config_lock);
    VideoConfig a = config, b = *cfg;
    gboolean changed = memcmp(&a, &b, sizeof a) != 0;
    /* The recording policy and live alignment do not need a new stream. */
    memset(&a.rec, 0, sizeof a.rec);
    memset(&b.rec, 0, sizeof b.rec);
    a.live_align = b.live_align = FALSE;
    /* Nor do the sub stream's settings; its own encoder reopens. */
    gboolean sub_changed = a.sub_h265 != b.sub_h265 || a.sub_width != b.sub_width || a.sub_height != b.sub_height ||
                           a.sub_fps < b.sub_fps || a.sub_fps > b.sub_fps;
    a.sub_h265 = b.sub_h265 = FALSE;
    a.sub_width = b.sub_width = a.sub_height = b.sub_height = 0;
    a.sub_fps = b.sub_fps = 0.0;
    gboolean encoder_changed = memcmp(&a, &b, sizeof a) != 0;
    config                   = *cfg;
    g_mutex_unlock(&config_lock);
    if (encoder_changed)
        g_atomic_int_set(&want_reopen, 1);
    if (sub_changed)
        substream_settings_changed();
    return changed;
}

void video_force_keyframe(void) {
    g_atomic_int_set(&want_keyframe, 1);
}

/* Latest detection time per kind, for objects-only recording. */
static GMutex trigger_lock;
static gint64 last_people_us   = 0;
static gint64 last_vehicles_us = 0;

void video_note_detection(gint64 utc_us, guint kinds) {
    g_mutex_lock(&trigger_lock);
    if ((kinds & TRIGGER_PEOPLE) && utc_us > last_people_us)
        last_people_us = utc_us;
    if ((kinds & TRIGGER_VEHICLES) && utc_us > last_vehicles_us)
        last_vehicles_us = utc_us;
    g_mutex_unlock(&trigger_lock);
}

static gint64 last_detection(guint mask) {
    gint64 t = 0;
    g_mutex_lock(&trigger_lock);
    if (mask & TRIGGER_PEOPLE)
        t = MAX(t, last_people_us);
    if (mask & TRIGGER_VEHICLES)
        t = MAX(t, last_vehicles_us);
    g_mutex_unlock(&trigger_lock);
    return t;
}

/* Objects-only recording state, used by the writer thread only. */
static gboolean recording_active = TRUE;
static gint64 last_written_us    = 0;

static void write_frame(TrackWriter* writer, const LiveFrame* f) {
    if (f->ts_us <= last_written_us)
        return; /* already written (overlapping pre-buffer) */
    writer_append(writer, f->ts_us, f->flags, f->data, f->size);
    last_written_us = f->ts_us;
}

/* Decides whether frame f is recorded. On the first detection, writes the pre-buffer from the live ring. */
static void record_frame(TrackWriter* writer, LiveRing* ring, const LiveFrame* f) {
    VideoConfig cfg;
    video_get_config(&cfg);
    gboolean active = TRUE;
    if (cfg.rec.objects_only) {
        gint64 last = last_detection(cfg.rec.trigger_mask);
        active      = last > 0 && f->ts_us - last <= (gint64)cfg.rec.post_s * G_USEC_PER_SEC;
    }
    if (active && !recording_active) {
        gint64 from = f->ts_us - (gint64)cfg.rec.pre_s * G_USEC_PER_SEC;
        guint64 seq = live_ring_key_at_or_before(ring, from);
        guint64 end = live_ring_next_seq(ring);
        for (; seq < end; seq++) {
            gboolean evicted = FALSE;
            LiveFrame* old   = live_ring_get(ring, seq, 0, &evicted);
            if (!old)
                continue;
            if (old->gen == f->gen) /* frames from before a format change cannot go in this segment */
                write_frame(writer, old);
            live_frame_unref(old);
        }
        if (cfg.rec.objects_only)
            syslog(LOG_INFO, "Objects in view: recording (with %u s before)", cfg.rec.pre_s);
        else
            syslog(LOG_INFO, "Continuous recording resumed");
    } else if (!active && recording_active) {
        writer_finish_segment(writer);
        syslog(LOG_INFO, "No objects for %u s: recording paused", cfg.rec.post_s);
    }
    recording_active = active;
    if (active)
        write_frame(writer, f);
    g_mutex_lock(&stats_lock);
    stats.recording = active;
    g_mutex_unlock(&stats_lock);
}

/* Two VDO calls are newer than some AXIS OS 12 releases (vdo_frame_get_utc_timestamp: VDOSTREAM_17.14,
 * vdo_buffer_is_contiguous: VDOSTREAM_17.8; AXIS OS 12.7.53 has neither, so a direct reference stops the app from
 * loading at all). They are looked up at run time instead. Without them, the frame's monotonic time is converted to
 * UTC, and a buffer is read flat, or in chunks when a flat read gives nothing. */
typedef guint64 (*FrameUtcFn)(VdoFrame*);
typedef gboolean (*BufferContiguousFn)(VdoBuffer*);
static FrameUtcFn frame_utc_fn;
static BufferContiguousFn buffer_contiguous_fn;
static gsize vdo_compat_done;

static void vdo_compat_init(void) {
    if (g_once_init_enter(&vdo_compat_done)) {
        frame_utc_fn         = (FrameUtcFn)dlsym(RTLD_DEFAULT, "vdo_frame_get_utc_timestamp");
        buffer_contiguous_fn = (BufferContiguousFn)dlsym(RTLD_DEFAULT, "vdo_buffer_is_contiguous");
        syslog(LOG_INFO, "VDO: frame UTC time %s; buffer contiguity %s",
               frame_utc_fn ? "from VDO" : "from the monotonic clock (older AXIS OS)",
               buffer_contiguous_fn ? "from VDO" : "assumed (older AXIS OS)");
        g_once_init_leave(&vdo_compat_done, 1);
    }
}

static guint64 frame_utc_us(VdoFrame* frame) {
    if (frame_utc_fn)
        return frame_utc_fn(frame);
    /* vdo_frame_get_timestamp is CLOCK_MONOTONIC in µs, the clock g_get_monotonic_time reads on Linux. */
    return (guint64)((gint64)vdo_frame_get_timestamp(frame) + (g_get_real_time() - g_get_monotonic_time()));
}

/* Copies a whole encoded frame. Streams are opened without "frame.chunks", so buffers are contiguous; a sparse
 * buffer (e.g. one chunk per H.265 tile) is still handled by taking every chunk until an empty one. */
LiveFrame* video_copy_frame(VdoBuffer* buffer, guint32 gen) {
    vdo_compat_init();
    VdoFrame* frame = vdo_buffer_get_frame(buffer);
    gboolean key    = vdo_frame_is_key(frame); /* IDR (H.26x) or KEY (AV1) frames */
    gsize size = vdo_frame_get_size(frame);
    if (size == 0 || size > ERS_MAX_FRAME)
        return NULL;
    guint64 utc_us = frame_utc_us(frame);
    LiveFrame* f   = live_frame_new((gint64)utc_us, key ? ERS_FLAG_KEY : 0u, (guint32)size);
    f->gen         = gen;

    gboolean contiguous = buffer_contiguous_fn ? buffer_contiguous_fn(buffer) : TRUE;
    if (contiguous) {
        gconstpointer data = vdo_buffer_get_data(buffer);
        if (data) {
            memcpy(f->data, data, size);
            return f;
        }
        if (buffer_contiguous_fn) {
            live_frame_unref(f);
            return NULL;
        }
        /* older AXIS OS: no contiguity query and no flat data, so read the chunks */
    }

    gsize off = 0;
    for (;;) {
        GError* error  = NULL;
        VdoChunk chunk = vdo_frame_take_chunk(frame, &error);
        if (chunk.type == VDO_CHUNK_ERROR || off + chunk.size > size) {
            g_clear_error(&error);
            live_frame_unref(f);
            return NULL;
        }
        if (chunk.size == 0)
            break;
        memcpy(f->data + off, chunk.data, chunk.size);
        off += chunk.size;
    }
    f->size = (guint32)off;
    return f;
}

static void account(const LiveFrame* f) {
    gint64 now = g_get_monotonic_time();
    g_mutex_lock(&stats_lock);
    stats.frames++;
    if (f->flags & ERS_FLAG_KEY)
        stats.keyframes++;
    if (window_start == 0)
        window_start = now;
    window_bytes += f->size;
    if (now - window_start >= 2 * G_USEC_PER_SEC) {
        guint64 elapsed   = (guint64)(now - window_start);
        stats.bitrate_bps = (guint32)(window_bytes * 8u * G_USEC_PER_SEC / elapsed);
        window_start      = now;
        window_bytes      = 0;
    }
    g_mutex_unlock(&stats_lock);
}

/* Creates and starts the stream. Only the capture thread touches `stream`. */
static gboolean open_stream(gboolean log_failure) {
    GError* error = NULL;
    VideoConfig config;
    video_get_config(&config);
    /* Codecs in order of preference: AV1, H.265, H.264, starting from the one set. */
    guint32 requested = config.codec;
    guint32 order[3];
    guint n = 0;
    if (requested == CODEC_BEST || requested == ERS_CODEC_AV1)
        order[n++] = ERS_CODEC_AV1;
    if (requested != ERS_CODEC_H264)
        order[n++] = ERS_CODEC_H265;
    order[n++] = ERS_CODEC_H264;

    gboolean refused = FALSE;
    VdoStream* s     = NULL;
    for (guint i = 0; i < n && !s; i++) {
        config.codec = order[i];
        s            = video_create_stream(&config, TRUE, &error);
        if (s)
            break;
        gchar* reason = g_strdup(error ? error->message : "unknown error");
        g_clear_error(&error);
        /* With the camera's own settings: if that works, the codec is there but these settings are not. */
        s = video_create_stream(&config, FALSE, &error);
        if (s) {
            refused = TRUE;
            if (log_failure)
                syslog(LOG_WARNING, "%s video with these settings refused (%s); using the camera's defaults", codec_label(order[i]), reason);
        } else if (i + 1 < n && log_failure) {
            syslog(LOG_INFO, "This camera cannot encode %s (%s); trying %s", codec_label(order[i]), reason, codec_label(order[i + 1]));
        }
        g_free(reason);
        if (!s)
            g_clear_error(&error);
    }
    if (!s)
        config.codec = order[0];
    g_mutex_lock(&stats_lock);
    stats.settings_refused = refused;
    stats.codec_requested  = requested;
    stats.codec_fallback   = s && requested != CODEC_BEST && config.codec != requested;
    g_mutex_unlock(&stats_lock);
    if (!s) {
        if (log_failure)
            syslog(LOG_ERR, "Cannot create video stream (will retry): %s", error ? error->message : "unknown error");
        g_clear_error(&error);
        return FALSE;
    }
    if (!vdo_stream_start(s, &error)) {
        if (log_failure)
            syslog(LOG_ERR, "Cannot start video stream (will retry): %s", error ? error->message : "unknown error");
        g_clear_error(&error);
        g_object_unref(s);
        return FALSE;
    }
    VdoMap* info = vdo_stream_get_info(s, &error);
    g_mutex_lock(&stats_lock);
    stats.codec = config.codec;
    if (info) {
        stats.width  = vdo_map_get_uint32(info, "width", 0);
        stats.height = vdo_map_get_uint32(info, "height", 0);
        stats.fps    = vdo_map_get_double(info, "framerate", 0.0);
        g_object_unref(info);
    } else {
        g_clear_error(&error);
    }
    guint32 fps_milli = (guint32)(stats.fps * 1000.0 + 0.5);
    const ErsHeader* cur = &formats[format_gen % FORMAT_SLOTS];
    if (format_gen == 0 || cur->codec != stats.codec || cur->width != stats.width || cur->height != stats.height ||
        cur->fps_milli != fps_milli) {
        format_gen++;
        formats[format_gen % FORMAT_SLOTS] = (ErsHeader){
            .codec = stats.codec, .width = (guint16)stats.width, .height = (guint16)stats.height, .fps_milli = fps_milli};
    }
    capture_gen = format_gen;
    if (config.dynamic_gop)
        syslog(LOG_INFO,
               "Video: %s %ux%u at %.2f fps, Zipstream %u, dynamic GOP %u..%u frames",
               codec_label(config.codec),
               stats.width,
               stats.height,
               stats.fps,
               config.zip_strength,
               config.gop,
               config.max_gop);
    else
        syslog(LOG_INFO,
               "Video: %s %ux%u at %.2f fps, Zipstream %u, keyframe every %u frames",
               codec_label(config.codec),
               stats.width,
               stats.height,
               stats.fps,
               config.zip_strength,
               config.gop);
    g_mutex_unlock(&stats_lock);
    stream = s;
    return TRUE;
}

static void close_stream(void) {
    if (stream) {
        g_object_unref(stream);
        stream = NULL;
    }
}

/* Sleeps up to ms, returning early when stopping. */
static void nap(guint ms) {
    for (guint waited = 0; waited < ms && g_atomic_int_get(&running); waited += 100)
        g_usleep(100 * 1000);
}

/* The camera may stop its video input at any time (another client changing the capture mode, a rotation change,
 * maintenance). Capture then reopens the stream instead of exiting, so storage and the API stay up. */
static gpointer capture_thread(gpointer data) {
    (void)data;
    LiveRing* ring      = track_ring(TRACK_VIDEO);
    guint failures      = 0;
    LiveFrame* partial  = NULL; /* the start of an AV1 temporal unit still being delivered */
    while (g_atomic_int_get(&running)) {
        if (stream && g_atomic_int_compare_and_exchange(&want_reopen, 1, 0)) {
            syslog(LOG_INFO, "Stream settings changed; reopening the video stream");
            close_stream();
        }
        if (!stream) {
            g_atomic_int_set(&want_reopen, 0);
            if (!open_stream(failures % 30 == 0)) {
                failures++;
                nap(failures < 5 ? 1000 : 2000);
                continue;
            }
            if (failures)
                syslog(LOG_INFO, "Video stream reopened after %u attempt(s)", failures);
            failures = 0;
        }
        GError* error = NULL;
        if (g_atomic_int_compare_and_exchange(&want_keyframe, 1, 0) && !vdo_stream_force_key_frame(stream, &error)) {
            syslog(LOG_WARNING, "Keyframe request refused: %s", error ? error->message : "unknown error");
            g_clear_error(&error);
        }
        VdoBuffer* buffer = vdo_stream_get_buffer(stream, &error);
        if (!buffer) {
            if (g_error_matches(error, VDO_ERROR, VDO_ERROR_NO_DATA)) {
                g_clear_error(&error);
                continue;
            }
            if (g_atomic_int_get(&running))
                syslog(LOG_WARNING, "Video stream interrupted (%s); reopening", error ? error->message : "unknown error");
            g_clear_error(&error);
            close_stream();
            nap(500);
            continue;
        }
        LiveFrame* f      = video_copy_frame(buffer, capture_gen);
        gboolean complete = vdo_buffer_is_complete(buffer); /* only AV1 delivers a temporal unit in parts */
        if (!vdo_stream_buffer_unref(stream, &buffer, &error))
            g_clear_error(&error);
        if (!f) {
            g_clear_pointer(&partial, live_frame_unref);
            continue;
        }
        if (partial) {
            LiveFrame* whole = live_frame_new(partial->ts_us, partial->flags | f->flags, partial->size + f->size);
            whole->gen       = partial->gen;
            memcpy(whole->data, partial->data, partial->size);
            memcpy(whole->data + partial->size, f->data, f->size);
            live_frame_unref(partial);
            live_frame_unref(f);
            partial = NULL;
            f       = whole;
        }
        if (!complete && f->size < ERS_MAX_FRAME / 2) {
            partial = f;
            continue;
        }
        account(f);
        /* The card is written on its own thread, so a slow card never holds up live video. */
        if (g_async_queue_length(write_queue) < WRITE_QUEUE_MAX) {
            g_async_queue_push(write_queue, live_frame_ref(f));
        } else {
            if (g_atomic_int_compare_and_exchange(&write_gap, 0, 1))
                syslog(LOG_WARNING, "The SD card is more than 30 s behind; dropping video until it catches up");
            g_mutex_lock(&stats_lock);
            stats.write_dropped++;
            g_mutex_unlock(&stats_lock);
        }
        live_ring_push(ring, f);
    }
    g_clear_pointer(&partial, live_frame_unref);
    close_stream();
    return NULL;
}

static gpointer writer_thread_main(gpointer data) {
    (void)data;
    TrackWriter* writer = track_writer(TRACK_VIDEO);
    LiveRing* ring      = track_ring(TRACK_VIDEO);
    guint32 written_gen = 0;
    for (;;) {
        LiveFrame* f = g_async_queue_timeout_pop(write_queue, 200 * 1000);
        if (!f) {
            if (!g_atomic_int_get(&running))
                break; /* capture has stopped and everything queued is written */
            continue;
        }
        if (g_atomic_int_compare_and_exchange(&write_gap, 1, 0)) {
            writer_finish_segment(writer); /* the writer resumes at the next keyframe */
            syslog(LOG_INFO, "SD card caught up; recording resumes at the next keyframe");
        }
        if (f->gen != written_gen) {
            /* Set here, not when the encoder reopens, so frames still queued from the old format keep it. */
            g_mutex_lock(&stats_lock);
            ErsHeader h = formats[f->gen % FORMAT_SLOTS];
            g_mutex_unlock(&stats_lock);
            writer_set_format(writer, h.codec, h.width, h.height, h.fps_milli / 1000.0);
            written_gen = f->gen;
        }
        record_frame(writer, ring, f);
        live_frame_unref(f);
    }
    return NULL;
}

gboolean video_start(const VideoConfig* cfg, GMainLoop* loop) {
    g_mutex_lock(&config_lock);
    config = *cfg;
    g_mutex_unlock(&config_lock);
    main_loop = loop;
    g_atomic_int_set(&running, 1);
    write_queue   = g_async_queue_new();
    writer_thread = g_thread_new("video-writer", writer_thread_main, NULL);
    thread        = g_thread_new("video", capture_thread, NULL);
    return TRUE;
}

void video_stop(void) {
    g_atomic_int_set(&running, 0);
    if (thread) {
        g_thread_join(thread);
        thread = NULL;
    }
    if (writer_thread) {
        g_thread_join(writer_thread); /* drains the queue first */
        writer_thread = NULL;
    }
    if (write_queue) {
        LiveFrame* left;
        while ((left = g_async_queue_try_pop(write_queue)))
            live_frame_unref(left);
        g_async_queue_unref(write_queue);
        write_queue = NULL;
    }
}

gboolean video_failed(void) {
    return g_atomic_int_get(&failed) != 0;
}

guint32 video_live_header(guint8* out) {
    g_mutex_lock(&stats_lock);
    ErsHeader h = formats[format_gen % FORMAT_SLOTS];
    guint32 gen = format_gen;
    g_mutex_unlock(&stats_lock);
    if (gen == 0)
        h.codec = ERS_CODEC_H264; /* nothing captured yet; the first frames end this stream and the client reconnects */
    h.start_us = 0;
    ers_encode_header(&h, out);
    return gen;
}

void video_stats(VideoStats* out) {
    g_mutex_lock(&stats_lock);
    *out = stats;
    g_mutex_unlock(&stats_lock);
}
