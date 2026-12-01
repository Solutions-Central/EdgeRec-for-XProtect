/* Activity: periods when the scene analytics saw people and/or vehicles, kept on the card as a small track so the
 * XProtect timeline can show them without reading the scene metadata. */
#ifndef EDGEREC_AXIS_ACTIVITY_H
#define EDGEREC_AXIS_ACTIVITY_H

#include <glib.h>

/* Called for every scene frame; kinds = TRIGGER_* seen in it (0 for an empty frame). */
void activity_note(gint64 utc_us, guint kinds);
/* Ends and stores the open period (shutdown). */
void activity_flush(void);
/* Appends {"ranges":[[start_us,end_us,kinds],...]} for periods overlapping [from, to] with any of the given kinds,
 * merging periods closer than gap_us. Includes the period in progress. */
void activity_append_json(GString* json, gint64 from_us, gint64 to_us, guint kinds, gint64 gap_us);

#endif
