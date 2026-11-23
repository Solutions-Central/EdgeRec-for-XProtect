/* HTTP API on localhost, reached through the camera's authenticated reverse proxy at /local/edgerec/api/. */
#ifndef EDGEREC_API_H
#define EDGEREC_API_H

#include <glib.h>

gboolean api_start(void);
void api_stop(void);

#endif
