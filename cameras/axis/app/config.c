#include "config.h"

#include "common.h"

#include <errno.h>
#include <glib/gstdio.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <syslog.h>

#define CONFIG_DIR   "/usr/local/packages/edgerec_axis/localdata"
#define CONFIG_FILE  CONFIG_DIR "/stream.conf"
#define CONFIG_GROUP "stream"

const gchar* const config_keys[] = {"codec", "resolution", "fps", "zipstream", "gop_mode", "gop_length", "max_gop",
                                    "bitrate_control", "bitrate_kbps", "compression", "h264_profile",
                                    "recording", "pre_buffer_s", "post_buffer_s", "live_align",
                                    "sub_codec", "sub_resolution", "sub_fps", NULL};

/* "recording": index = TRIGGER_* mask when objects-only, 0 = continuous. */
static const gchar* const recording_names[] = {"continuous", "people", "vehicles", "people_vehicles"};

static const gchar* const zip_names[] = {"off", "low", "medium", "high", "higher", "extreme"};
static const gchar* const rc_names[]  = {"cbr", "vbr", "mbr", "abr"}; /* index = VdoRateControlMode */
static const gchar* const profile_names[] = {"baseline", "main", "high"}; /* index = VdoH264Profile */

void config_defaults(VideoConfig* cfg) {
    memset(cfg, 0, sizeof *cfg);
    cfg->width        = 0; /* native */
    cfg->height       = 0;
    cfg->fps          = 15.0;
    cfg->codec        = CODEC_BEST; /* AV1 where the camera has it (ARTPEC-9), else H.265, else H.264 */
    cfg->gop          = 30;
    cfg->zip_strength = 30;
    cfg->dynamic_gop  = TRUE;
    cfg->max_gop      = 150;
    cfg->rc_mode      = 1; /* VBR */
    cfg->bitrate_kbps = 0;
    cfg->compression  = 30;
    cfg->h264_profile = 1; /* main */
    cfg->rec.objects_only = TRUE; /* record people and vehicles */
    cfg->rec.trigger_mask = TRIGGER_PEOPLE | TRIGGER_VEHICLES;
    cfg->rec.pre_s        = 3;
    cfg->rec.post_s       = 5;
    cfg->live_align       = TRUE;
    cfg->sub_h265         = FALSE; /* H.264: every client decodes it cheaply */
    cfg->sub_width        = 0;     /* auto: below 1 MP in the native aspect ratio */
    cfg->sub_height       = 0;
    cfg->sub_fps          = 10.0;
}

static gboolean parse_uint(const gchar* value, guint min, guint max, guint* out) {
    gchar* end = NULL;
    errno      = 0;
    guint64 v  = g_ascii_strtoull(value, &end, 10);
    if (errno || end == value || *end != '\0' || v < min || v > max)
        return FALSE;
    *out = (guint)v;
    return TRUE;
}

static gint index_of(const gchar* const* names, gsize n, const gchar* value) {
    for (gsize i = 0; i < n; i++)
        if (g_ascii_strcasecmp(names[i], value) == 0)
            return (gint)i;
    return -1;
}

gboolean config_set(VideoConfig* cfg, const gchar* key, const gchar* value, GString* err) {
    guint u = 0;
    gint i  = -1;
    if (g_strcmp0(key, "codec") == 0) {
        if (g_ascii_strcasecmp(value, "h264") == 0)
            cfg->codec = ERS_CODEC_H264;
        else if (g_ascii_strcasecmp(value, "h265") == 0)
            cfg->codec = ERS_CODEC_H265;
        else if (g_ascii_strcasecmp(value, "av1") == 0)
            cfg->codec = ERS_CODEC_AV1;
        else if (g_ascii_strcasecmp(value, "best") == 0)
            cfg->codec = CODEC_BEST;
        else
            goto bad;
    } else if (g_strcmp0(key, "resolution") == 0) {
        guint w = 0, h = 0;
        if (g_ascii_strcasecmp(value, "native") == 0) {
            cfg->width = cfg->height = 0;
        } else if (sscanf(value, "%ux%u", &w, &h) == 2 && w >= 16 && h >= 16 && w <= 8192 && h <= 8192) {
            cfg->width  = w;
            cfg->height = h;
        } else {
            goto bad;
        }
    } else if (g_strcmp0(key, "fps") == 0) {
        gchar* end = NULL;
        gdouble v  = g_ascii_strtod(value, &end);
        if (end == value || *end != '\0' || v < 1.0 || v > 60.0)
            goto bad;
        cfg->fps = v;
    } else if (g_strcmp0(key, "zipstream") == 0) {
        if ((i = index_of(zip_names, G_N_ELEMENTS(zip_names), value)) >= 0)
            cfg->zip_strength = (guint)i * 10;
        else if (parse_uint(value, 0, 50, &u) && u % 10 == 0)
            cfg->zip_strength = u;
        else
            goto bad;
    } else if (g_strcmp0(key, "gop_mode") == 0) {
        if (g_ascii_strcasecmp(value, "dynamic") == 0)
            cfg->dynamic_gop = TRUE;
        else if (g_ascii_strcasecmp(value, "fixed") == 0)
            cfg->dynamic_gop = FALSE;
        else
            goto bad;
    } else if (g_strcmp0(key, "gop_length") == 0) {
        if (!parse_uint(value, 1, 1023, &cfg->gop))
            goto bad;
    } else if (g_strcmp0(key, "max_gop") == 0) {
        if (!parse_uint(value, 1, 1023, &cfg->max_gop))
            goto bad;
    } else if (g_strcmp0(key, "bitrate_control") == 0) {
        if ((i = index_of(rc_names, G_N_ELEMENTS(rc_names), value)) < 1) /* CBR is not offered */
            goto bad;
        cfg->rc_mode = (guint)i;
    } else if (g_strcmp0(key, "bitrate_kbps") == 0) {
        if (!parse_uint(value, 0, 100000, &cfg->bitrate_kbps))
            goto bad;
    } else if (g_strcmp0(key, "compression") == 0) {
        if (!parse_uint(value, 0, 100, &cfg->compression))
            goto bad;
    } else if (g_strcmp0(key, "h264_profile") == 0) {
        if ((i = index_of(profile_names, G_N_ELEMENTS(profile_names), value)) < 0)
            goto bad;
        cfg->h264_profile = (guint)i;
    } else if (g_strcmp0(key, "recording") == 0) {
        if ((i = index_of(recording_names, G_N_ELEMENTS(recording_names), value)) < 0)
            goto bad;
        cfg->rec.objects_only = i != 0;
        if (i != 0)
            cfg->rec.trigger_mask = (guint)i;
    } else if (g_strcmp0(key, "pre_buffer_s") == 0) {
        if (!parse_uint(value, 0, 30, &cfg->rec.pre_s))
            goto bad;
    } else if (g_strcmp0(key, "post_buffer_s") == 0) {
        if (!parse_uint(value, 0, 120, &cfg->rec.post_s))
            goto bad;
    } else if (g_strcmp0(key, "sub_codec") == 0) {
        if (g_ascii_strcasecmp(value, "h264") == 0)
            cfg->sub_h265 = FALSE;
        else if (g_ascii_strcasecmp(value, "h265") == 0)
            cfg->sub_h265 = TRUE;
        else
            goto bad;
    } else if (g_strcmp0(key, "sub_resolution") == 0) {
        guint w = 0, h = 0;
        if (g_ascii_strcasecmp(value, "auto") == 0) {
            cfg->sub_width = cfg->sub_height = 0;
        } else if (sscanf(value, "%ux%u", &w, &h) == 2 && w >= 16 && h >= 16 && w <= 8192 && h <= 8192) {
            cfg->sub_width  = w;
            cfg->sub_height = h;
        } else {
            goto bad;
        }
    } else if (g_strcmp0(key, "sub_fps") == 0) {
        gchar* end = NULL;
        gdouble v  = g_ascii_strtod(value, &end);
        if (end == value || *end != '\0' || v < 1.0 || v > 60.0)
            goto bad;
        cfg->sub_fps = v;
    } else if (g_strcmp0(key, "live_align") == 0) {
        if (g_ascii_strcasecmp(value, "auto") == 0)
            cfg->live_align = TRUE;
        else if (g_ascii_strcasecmp(value, "off") == 0)
            cfg->live_align = FALSE;
        else
            goto bad;
    } else {
        g_string_append_printf(err, "unknown setting '%s'; ", key);
        return FALSE;
    }
    return TRUE;
bad:
    g_string_append_printf(err, "invalid %s '%s'; ", key, value);
    return FALSE;
}

gboolean config_check(const VideoConfig* cfg, GString* err) {
    if (cfg->dynamic_gop && cfg->max_gop < cfg->gop) {
        g_string_append(err, "max_gop must be at least gop_length; ");
        return FALSE;
    }
    if ((cfg->rc_mode == 2 || cfg->rc_mode == 3) && cfg->bitrate_kbps == 0) {
        g_string_append(err, "bitrate_kbps is required for mbr and abr; ");
        return FALSE;
    }
    return TRUE;
}

void config_append_json(GString* j, const VideoConfig* cfg) {
    gchar res[32];
    if (cfg->width && cfg->height)
        g_snprintf(res, sizeof res, "%ux%u", cfg->width, cfg->height);
    else
        g_strlcpy(res, "native", sizeof res);
    g_string_append_printf(j,
                           "\"codec\":\"%s\",\"resolution\":\"%s\",\"fps\":%g,\"zipstream\":\"%s\",\"gop_mode\":\"%s\","
                           "\"gop_length\":%u,\"max_gop\":%u,\"bitrate_control\":\"%s\",\"bitrate_kbps\":%u,"
                           "\"compression\":%u,\"h264_profile\":\"%s\"",
                           codec_name(cfg->codec),
                           res,
                           cfg->fps,
                           zip_names[MIN(cfg->zip_strength / 10, 5u)],
                           cfg->dynamic_gop ? "dynamic" : "fixed",
                           cfg->gop,
                           cfg->max_gop,
                           rc_names[MIN(cfg->rc_mode, 3u)],
                           cfg->bitrate_kbps,
                           cfg->compression,
                           profile_names[MIN(cfg->h264_profile, 2u)]);
    g_string_append_printf(j,
                           ",\"recording\":\"%s\",\"pre_buffer_s\":%u,\"post_buffer_s\":%u",
                           recording_names[cfg->rec.objects_only ? MIN(cfg->rec.trigger_mask, 3u) : 0u],
                           cfg->rec.pre_s,
                           cfg->rec.post_s);
    g_string_append_printf(j, ",\"live_align\":\"%s\"", cfg->live_align ? "auto" : "off");
    gchar sub[32];
    if (cfg->sub_width && cfg->sub_height)
        g_snprintf(sub, sizeof sub, "%ux%u", cfg->sub_width, cfg->sub_height);
    else
        g_strlcpy(sub, "auto", sizeof sub);
    g_string_append_printf(j,
                           ",\"sub_codec\":\"%s\",\"sub_resolution\":\"%s\",\"sub_fps\":%g",
                           cfg->sub_h265 ? "h265" : "h264",
                           sub,
                           cfg->sub_fps);
}

void config_load(VideoConfig* cfg) {
    config_defaults(cfg);
    GKeyFile* kf  = g_key_file_new();
    GError* error = NULL;
    if (!g_key_file_load_from_file(kf, CONFIG_FILE, G_KEY_FILE_NONE, &error)) {
        if (!g_error_matches(error, G_FILE_ERROR, G_FILE_ERROR_NOENT))
            syslog(LOG_WARNING, "Cannot read %s: %s; using defaults", CONFIG_FILE, error->message);
        g_clear_error(&error);
        g_key_file_free(kf);
        return;
    }
    VideoConfig loaded = *cfg;
    GString* err       = g_string_new(NULL);
    for (const gchar* const* k = config_keys; *k; k++) {
        gchar* v = g_key_file_get_string(kf, CONFIG_GROUP, *k, NULL);
        if (v)
            config_set(&loaded, *k, v, err);
        g_free(v);
    }
    if (err->len)
        syslog(LOG_WARNING, "Ignored stored settings: %s", err->str);
    if (config_check(&loaded, err))
        *cfg = loaded;
    else
        syslog(LOG_WARNING, "Stored settings rejected (%s); using defaults", err->str);
    g_string_free(err, TRUE);
    g_key_file_free(kf);
}

gboolean config_save(const VideoConfig* cfg) {
    GString* j = g_string_new(NULL);
    config_append_json(j, cfg);
    /* Store the same strings the API uses: re-read them from the JSON members. */
    GKeyFile* kf = g_key_file_new();
    gchar** parts = g_strsplit(j->str, ",", -1);
    for (gchar** p = parts; *p; p++) {
        gchar** kv = g_strsplit(*p, ":", 2);
        if (kv[0] && kv[1]) {
            gchar* key = g_strdup(kv[0]);
            gchar* val = g_strdup(kv[1]);
            g_strdelimit(key, "\"", ' ');
            g_strdelimit(val, "\"", ' ');
            g_key_file_set_string(kf, CONFIG_GROUP, g_strstrip(key), g_strstrip(val));
            g_free(key);
            g_free(val);
        }
        g_strfreev(kv);
    }
    g_strfreev(parts);
    g_string_free(j, TRUE);

    GError* error = NULL;
    gboolean ok   = g_mkdir_with_parents(CONFIG_DIR, 0750) == 0 && g_key_file_save_to_file(kf, CONFIG_FILE, &error);
    if (!ok) {
        syslog(LOG_WARNING, "Cannot save %s: %s", CONFIG_FILE, error ? error->message : g_strerror(errno));
        g_clear_error(&error);
    }
    g_key_file_free(kf);
    return ok;
}
