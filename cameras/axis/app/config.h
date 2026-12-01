/* Stream (recording) settings: defaults, validation, persistence and JSON. */
#ifndef EDGEREC_AXIS_CONFIG_H
#define EDGEREC_AXIS_CONFIG_H

#include <glib.h>

#include "video.h"

/* Defaults: H.264 at the camera's full native resolution, 15 fps, Zipstream high, dynamic GOP up to 10 s. */
void config_defaults(VideoConfig* cfg);
/* Defaults overridden by what was saved on the camera. */
void config_load(VideoConfig* cfg);
gboolean config_save(const VideoConfig* cfg);

/* Sets one setting from its API form (see docs/FORMAT.md). On a bad value returns FALSE and fills err. */
gboolean config_set(VideoConfig* cfg, const gchar* key, const gchar* value, GString* err);
/* Checks combinations (e.g. max GOP >= GOP length). */
gboolean config_check(const VideoConfig* cfg, GString* err);
/* The settings as JSON object members (no braces), e.g. "codec":"h264",... */
void config_append_json(GString* json, const VideoConfig* cfg);

/* The setting names, in API order. */
extern const gchar* const config_keys[];

#endif
