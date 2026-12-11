/*
 * mannyconnect-rdp - MannyConnect's built-in RDP client for macOS and Linux.
 * SPDX-License-Identifier: MIT
 *
 * A headless FreeRDP 3 client. MannyConnect starts it for each RDP tab and talks to it over standard input and
 * output, one command per line (src/MannyConnect.Core/Launching/RdpHelper.cs is the other side):
 *
 *   helper -> app   SURFACE <w> <h> <stride> <b64 path>   new screen buffer (32-bit BGRX) in a shared file
 *                   DIRTY <x> <y> <w> <h>                  part of the buffer changed
 *                   CONNECTED <w> <h>
 *                   CERT <changed> <b64 host> <port> <b64 subject> <b64 issuer> <b64 fingerprint> <b64 old fingerprint>
 *                   CLIP <b64 utf-8 text>                  text copied in the remote session
 *                   END <last error> <server reason> <b64 error name> <b64 error text> <b64 reason text>
 *   app -> helper   KEY <down> <scancode> <extended>
 *                   MOUSE <flags> <x> <y>  /  XMOUSE <flags> <x> <y>
 *                   RESIZE <w> <h>                         dynamic resolution (display control channel)
 *                   CLIP <b64 utf-8 text>                  text copied on this computer
 *                   CERT <0 reject | 1 trust and remember | 2 this session only>
 *                   QUIT
 *
 * Connection settings come in FreeRDP's own command-line syntax, one argument per line, as the first lines on standard
 * input (started with --args-on-stdin), ended by a line "ARGS-END". They include the password, so they never go on
 * the command line or in the environment, where other processes of the same user could read them (ps -E,
 * /proc/<pid>/environ). For testing, /args-from:env:<name> still works.
 * FreeRDP's diagnostics go to standard error (WLOG_LEVEL=DEBUG for more).
 *
 * It's a separate program, not a library inside MannyConnect, because FreeRDP is Apache 2.0 licensed, which can't
 * be combined with GPL v2 code in one program, and so that a crash in the RDP stack can't take MannyConnect down.
 * This file is MIT licensed (see LICENSE next to it).
 */

#define _GNU_SOURCE /* getline, ssize_t */

#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>

#include <winpr/crt.h>
#include <winpr/interlocked.h>
#include <winpr/string.h>
#include <winpr/synch.h>
#include <winpr/thread.h>
#include <winpr/user.h>
#include <winpr/wlog.h>

#include <freerdp/freerdp.h>
#include <freerdp/client.h>
#include <freerdp/client/channels.h>
#include <freerdp/client/cliprdr.h>
#include <freerdp/client/cmdline.h>
#include <freerdp/client/disp.h>
#include <freerdp/crypto/certificate.h>
#include <freerdp/error.h>
#include <freerdp/event.h>
#include <freerdp/gdi/gdi.h>
#include <freerdp/input.h>
#include <freerdp/scancode.h>
#include <freerdp/settings.h>
#include <freerdp/version.h>

#define MC_VERSION "1.0.0"
#define MC_FORMAT PIXEL_FORMAT_BGRX32

typedef struct mc_command
{
	char* line;
	struct mc_command* next;
} mcCommand;

typedef struct
{
	rdpClientContext common;

	DispClientContext* disp;
	CliprdrClientContext* cliprdr;

	/* Current shared screen buffer. */
	BYTE* surface;
	size_t surfaceSize;
	UINT32 width;
	UINT32 height;
	int surfaceSeq;
	const char* surfaceDir;

	/* Commands from MannyConnect, run on the main thread. */
	CRITICAL_SECTION commandLock;
	mcCommand* head;
	mcCommand* tail;
	HANDLE commandEvent;
	volatile BOOL quit;

	/* Certificate questions: the main thread waits for the stdin thread to deliver the answer. */
	HANDLE certEvent;
	volatile LONG certAnswer;

	/* Clipboard text copied on this computer (UTF-16LE with terminator), offered to the server. */
	CRITICAL_SECTION clipLock;
	WCHAR* localClip;
	size_t localClipBytes;
} mcContext;

static CRITICAL_SECTION g_outLock;
static mcContext* g_mc = NULL;

/* ------------------------------------------------------------------------------------------- output */

static void emit(const char* fmt, ...)
{
	va_list ap;
	EnterCriticalSection(&g_outLock);
	va_start(ap, fmt);
	vfprintf(stdout, fmt, ap);
	va_end(ap);
	fputc('\n', stdout);
	fflush(stdout);
	LeaveCriticalSection(&g_outLock);
}

static const char B64_CHARS[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

/* Base64 of a byte string; "" for NULL. Caller frees. */
static char* b64_encode(const BYTE* data, size_t len)
{
	size_t outLen = 4 * ((len + 2) / 3);
	char* out = malloc(outLen + 1);
	if (!out)
		return NULL;
	size_t o = 0;
	for (size_t i = 0; i < len; i += 3)
	{
		UINT32 v = (UINT32)data[i] << 16;
		if (i + 1 < len)
			v |= (UINT32)data[i + 1] << 8;
		if (i + 2 < len)
			v |= data[i + 2];
		out[o++] = B64_CHARS[(v >> 18) & 0x3F];
		out[o++] = B64_CHARS[(v >> 12) & 0x3F];
		out[o++] = (i + 1 < len) ? B64_CHARS[(v >> 6) & 0x3F] : '=';
		out[o++] = (i + 2 < len) ? B64_CHARS[v & 0x3F] : '=';
	}
	out[o] = '\0';
	return out;
}

static char* b64_str(const char* s)
{
	return b64_encode((const BYTE*)(s ? s : ""), s ? strlen(s) : 0);
}

static int b64_value(char c)
{
	const char* p = strchr(B64_CHARS, c);
	return (c && p) ? (int)(p - B64_CHARS) : -1;
}

/* Decodes base64 into a NUL-terminated buffer. Caller frees. */
static char* b64_decode(const char* in, size_t* outLen)
{
	size_t len = strlen(in);
	char* out = malloc(len / 4 * 3 + 4);
	if (!out)
		return NULL;
	size_t o = 0;
	UINT32 acc = 0;
	int bits = 0;
	for (size_t i = 0; i < len; i++)
	{
		if (in[i] == '=')
			break;
		int v = b64_value(in[i]);
		if (v < 0)
		{
			free(out);
			return NULL;
		}
		acc = (acc << 6) | (UINT32)v;
		bits += 6;
		if (bits >= 8)
		{
			bits -= 8;
			out[o++] = (char)((acc >> bits) & 0xFF);
		}
	}
	out[o] = '\0';
	if (outLen)
		*outLen = o;
	return out;
}

/* ------------------------------------------------------------------------------------------- screen buffer */

static void mc_nofree(void* p)
{
	(void)p; /* the shared mapping is unmapped by us, not by FreeRDP's GDI */
}

/* Creates a shared file for a w x h screen and announces it. The app maps it and deletes the file. */
static BYTE* mc_create_surface(mcContext* mc, UINT32 w, UINT32 h, UINT32* stride, size_t* size)
{
	char path[4096];
	*stride = w * 4;
	*size = (size_t)(*stride) * h;
	if (snprintf(path, sizeof(path), "%s/surface-%d", mc->surfaceDir, ++mc->surfaceSeq) >= (int)sizeof(path))
		return NULL;

	int fd = open(path, O_RDWR | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
	if (fd < 0)
		return NULL;
	if (ftruncate(fd, (off_t)*size) != 0)
	{
		close(fd);
		unlink(path);
		return NULL;
	}
	void* p = mmap(NULL, *size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
	close(fd);
	if (p == MAP_FAILED)
	{
		unlink(path);
		return NULL;
	}
	memset(p, 0, *size);

	char* b = b64_str(path);
	emit("SURFACE %u %u %u %s", w, h, *stride, b ? b : "");
	free(b);
	return (BYTE*)p;
}

static BOOL mc_end_paint(rdpContext* context)
{
	rdpGdi* gdi = context->gdi;
	if (!gdi || !gdi->primary || !gdi->primary->hdc || !gdi->primary->hdc->hwnd)
		return TRUE;
	HGDI_WND hwnd = gdi->primary->hdc->hwnd;
	if (!hwnd->invalid || hwnd->invalid->null)
		return TRUE;
	emit("DIRTY %d %d %d %d", hwnd->invalid->x, hwnd->invalid->y, hwnd->invalid->w, hwnd->invalid->h);
	hwnd->invalid->null = TRUE;
	hwnd->ninvalid = 0;
	return TRUE;
}

static BOOL mc_desktop_resize(rdpContext* context)
{
	mcContext* mc = (mcContext*)context;
	rdpSettings* settings = context->settings;
	UINT32 w = freerdp_settings_get_uint32(settings, FreeRDP_DesktopWidth);
	UINT32 h = freerdp_settings_get_uint32(settings, FreeRDP_DesktopHeight);
	if (w == mc->width && h == mc->height)
		return TRUE;

	UINT32 stride = 0;
	size_t size = 0;
	BYTE* buffer = mc_create_surface(mc, w, h, &stride, &size);
	if (!buffer)
		return FALSE;
	if (!gdi_resize_ex(context->gdi, w, h, stride, MC_FORMAT, buffer, mc_nofree))
	{
		munmap(buffer, size);
		return FALSE;
	}
	if (mc->surface)
		munmap(mc->surface, mc->surfaceSize);
	mc->surface = buffer;
	mc->surfaceSize = size;
	mc->width = w;
	mc->height = h;
	emit("DIRTY 0 0 %u %u", w, h);
	return TRUE;
}

/* ------------------------------------------------------------------------------------------- clipboard */

static UINT mc_send_format_list(mcContext* mc)
{
	if (!mc->cliprdr)
		return CHANNEL_RC_OK;
	CLIPRDR_FORMAT format = { 0 };
	format.formatId = CF_UNICODETEXT;
	CLIPRDR_FORMAT_LIST list = { 0 };
	list.common.msgType = CB_FORMAT_LIST;
	EnterCriticalSection(&mc->clipLock);
	list.numFormats = mc->localClip ? 1 : 0;
	LeaveCriticalSection(&mc->clipLock);
	list.formats = &format;
	return mc->cliprdr->ClientFormatList(mc->cliprdr, &list);
}

static UINT mc_cliprdr_monitor_ready(CliprdrClientContext* cliprdr, const CLIPRDR_MONITOR_READY* ready)
{
	(void)ready;
	mcContext* mc = (mcContext*)cliprdr->custom;
	CLIPRDR_GENERAL_CAPABILITY_SET general = { 0 };
	general.capabilitySetType = CB_CAPSTYPE_GENERAL;
	general.capabilitySetLength = 12;
	general.version = CB_CAPS_VERSION_2;
	general.generalFlags = CB_USE_LONG_FORMAT_NAMES;
	CLIPRDR_CAPABILITIES caps = { 0 };
	caps.cCapabilitiesSets = 1;
	caps.capabilitySets = (CLIPRDR_CAPABILITY_SET*)&general;
	UINT rc = cliprdr->ClientCapabilities(cliprdr, &caps);
	if (rc != CHANNEL_RC_OK)
		return rc;
	return mc_send_format_list(mc);
}

static UINT mc_cliprdr_server_capabilities(CliprdrClientContext* cliprdr, const CLIPRDR_CAPABILITIES* caps)
{
	(void)cliprdr;
	(void)caps;
	return CHANNEL_RC_OK;
}

static UINT mc_cliprdr_server_format_list(CliprdrClientContext* cliprdr, const CLIPRDR_FORMAT_LIST* list)
{
	CLIPRDR_FORMAT_LIST_RESPONSE response = { 0 };
	response.common.msgType = CB_FORMAT_LIST_RESPONSE;
	response.common.msgFlags = CB_RESPONSE_OK;
	UINT rc = cliprdr->ClientFormatListResponse(cliprdr, &response);
	if (rc != CHANNEL_RC_OK)
		return rc;

	/* Text only: ask for it as soon as the remote side copies some. */
	for (UINT32 i = 0; i < list->numFormats; i++)
	{
		if (list->formats[i].formatId == CF_UNICODETEXT)
		{
			CLIPRDR_FORMAT_DATA_REQUEST request = { 0 };
			request.common.msgType = CB_FORMAT_DATA_REQUEST;
			request.requestedFormatId = CF_UNICODETEXT;
			return cliprdr->ClientFormatDataRequest(cliprdr, &request);
		}
	}
	return CHANNEL_RC_OK;
}

static UINT mc_cliprdr_server_format_list_response(CliprdrClientContext* cliprdr, const CLIPRDR_FORMAT_LIST_RESPONSE* r)
{
	(void)cliprdr;
	(void)r;
	return CHANNEL_RC_OK;
}

static UINT mc_cliprdr_server_format_data_request(CliprdrClientContext* cliprdr, const CLIPRDR_FORMAT_DATA_REQUEST* request)
{
	mcContext* mc = (mcContext*)cliprdr->custom;
	CLIPRDR_FORMAT_DATA_RESPONSE response = { 0 };
	response.common.msgType = CB_FORMAT_DATA_RESPONSE;
	EnterCriticalSection(&mc->clipLock);
	if (request->requestedFormatId == CF_UNICODETEXT && mc->localClip)
	{
		response.common.msgFlags = CB_RESPONSE_OK;
		response.common.dataLen = (UINT32)mc->localClipBytes;
		response.requestedFormatData = (const BYTE*)mc->localClip;
	}
	else
	{
		response.common.msgFlags = CB_RESPONSE_FAIL;
	}
	UINT rc = cliprdr->ClientFormatDataResponse(cliprdr, &response);
	LeaveCriticalSection(&mc->clipLock);
	return rc;
}

static UINT mc_cliprdr_server_format_data_response(CliprdrClientContext* cliprdr, const CLIPRDR_FORMAT_DATA_RESPONSE* response)
{
	(void)cliprdr;
	if (!(response->common.msgFlags & CB_RESPONSE_OK) || !response->requestedFormatData || response->common.dataLen < 2)
		return CHANNEL_RC_OK;

	size_t chars = response->common.dataLen / sizeof(WCHAR);
	const WCHAR* text = (const WCHAR*)response->requestedFormatData;
	while (chars > 0 && text[chars - 1] == 0)
		chars--;
	size_t utf8Len = 0;
	char* utf8 = ConvertWCharNToUtf8Alloc(text, chars, &utf8Len);
	if (!utf8)
		return CHANNEL_RC_OK;
	char* b = b64_encode((const BYTE*)utf8, utf8Len);
	if (b)
		emit("CLIP %s", b);
	free(b);
	free(utf8);
	return CHANNEL_RC_OK;
}

static void mc_cliprdr_init(mcContext* mc, CliprdrClientContext* cliprdr)
{
	mc->cliprdr = cliprdr;
	cliprdr->custom = mc;
	cliprdr->MonitorReady = mc_cliprdr_monitor_ready;
	cliprdr->ServerCapabilities = mc_cliprdr_server_capabilities;
	cliprdr->ServerFormatList = mc_cliprdr_server_format_list;
	cliprdr->ServerFormatListResponse = mc_cliprdr_server_format_list_response;
	cliprdr->ServerFormatDataRequest = mc_cliprdr_server_format_data_request;
	cliprdr->ServerFormatDataResponse = mc_cliprdr_server_format_data_response;
}

static void mc_set_local_clipboard(mcContext* mc, const char* b64)
{
	size_t len = 0;
	char* utf8 = b64_decode(b64, &len);
	if (!utf8)
		return;
	size_t wchars = 0;
	WCHAR* w = ConvertUtf8ToWCharAlloc(utf8, &wchars);
	free(utf8);
	if (!w)
		return;
	EnterCriticalSection(&mc->clipLock);
	free(mc->localClip);
	mc->localClip = w;
	mc->localClipBytes = (wchars + 1) * sizeof(WCHAR);
	LeaveCriticalSection(&mc->clipLock);
	mc_send_format_list(mc);
}

/* ------------------------------------------------------------------------------------------- channels */

static void mc_on_channel_connected(void* context, const ChannelConnectedEventArgs* e)
{
	mcContext* mc = (mcContext*)context;
	if (strcmp(e->name, DISP_DVC_CHANNEL_NAME) == 0)
		mc->disp = (DispClientContext*)e->pInterface;
	else if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0)
		mc_cliprdr_init(mc, (CliprdrClientContext*)e->pInterface);
	else
		freerdp_client_OnChannelConnectedEventHandler(context, e);
}

static void mc_on_channel_disconnected(void* context, const ChannelDisconnectedEventArgs* e)
{
	mcContext* mc = (mcContext*)context;
	if (strcmp(e->name, DISP_DVC_CHANNEL_NAME) == 0)
		mc->disp = NULL;
	else if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0)
	{
		if (mc->cliprdr)
			mc->cliprdr->custom = NULL;
		mc->cliprdr = NULL;
	}
	else
		freerdp_client_OnChannelDisconnectedEventHandler(context, e);
}

/* ------------------------------------------------------------------------------------------- callbacks */

static BOOL mc_pre_connect(freerdp* instance)
{
	rdpSettings* settings = instance->context->settings;
	if (!freerdp_settings_set_uint32(settings, FreeRDP_OsMajorType, OSMAJORTYPE_UNIX) ||
	    !freerdp_settings_set_uint32(settings, FreeRDP_OsMinorType, OSMINORTYPE_UNSPECIFIED))
		return FALSE;
	PubSub_SubscribeChannelConnected(instance->context->pubSub, mc_on_channel_connected);
	PubSub_SubscribeChannelDisconnected(instance->context->pubSub, mc_on_channel_disconnected);
	return TRUE;
}

static BOOL mc_post_connect(freerdp* instance)
{
	mcContext* mc = (mcContext*)instance->context;
	rdpSettings* settings = instance->context->settings;
	UINT32 w = freerdp_settings_get_uint32(settings, FreeRDP_DesktopWidth);
	UINT32 h = freerdp_settings_get_uint32(settings, FreeRDP_DesktopHeight);
	UINT32 stride = 0;
	size_t size = 0;
	BYTE* buffer = mc_create_surface(mc, w, h, &stride, &size);
	if (!buffer)
		return FALSE;
	if (!gdi_init_ex(instance, MC_FORMAT, stride, buffer, mc_nofree))
	{
		munmap(buffer, size);
		return FALSE;
	}
	mc->surface = buffer;
	mc->surfaceSize = size;
	mc->width = w;
	mc->height = h;
	instance->context->update->EndPaint = mc_end_paint;
	instance->context->update->DesktopResize = mc_desktop_resize;
	emit("CONNECTED %u %u", w, h);
	return TRUE;
}

static void mc_post_disconnect(freerdp* instance)
{
	if (!instance || !instance->context)
		return;
	PubSub_UnsubscribeChannelConnected(instance->context->pubSub, mc_on_channel_connected);
	PubSub_UnsubscribeChannelDisconnected(instance->context->pubSub, mc_on_channel_disconnected);
	gdi_free(instance);
}

/* MannyConnect asks for the password before starting the helper, so there's nothing more to ask here. */
static BOOL mc_authenticate_ex(freerdp* instance, char** username, char** password, char** domain, rdp_auth_reason reason)
{
	(void)instance;
	(void)username;
	(void)password;
	(void)domain;
	(void)reason;
	return TRUE;
}

/* FreeRDP may pass a PEM certificate instead of a fingerprint; show the SHA-256 fingerprint either way. */
static char* mc_fingerprint(const char* value, BOOL isPem)
{
	if (!value)
		return _strdup("");
	if (!isPem)
		return _strdup(value);
	rdpCertificate* cert = freerdp_certificate_new_from_pem(value);
	if (!cert)
		return _strdup("(unreadable certificate)");
	char* fp = freerdp_certificate_get_fingerprint_by_hash(cert, "sha256");
	freerdp_certificate_free(cert);
	return fp ? fp : _strdup("(unreadable certificate)");
}

static DWORD mc_ask_certificate(BOOL changed, const char* host, UINT16 port, const char* subject, const char* issuer,
                                const char* fingerprint, const char* oldFingerprint, DWORD flags)
{
	mcContext* mc = g_mc;
	char* fp = mc_fingerprint(fingerprint, (flags & VERIFY_CERT_FLAG_FP_IS_PEM) != 0);
	char* oldFp = mc_fingerprint(oldFingerprint, (flags & VERIFY_CERT_FLAG_FP_IS_PEM) != 0);
	char* bHost = b64_str(host);
	char* bSubject = b64_str(subject);
	char* bIssuer = b64_str(issuer);
	char* bFp = b64_str(fp);
	char* bOld = b64_str(oldFp);

	ResetEvent(mc->certEvent);
	InterlockedExchange(&mc->certAnswer, 0);
	emit("CERT %d %s %u %s %s %s %s", changed ? 1 : 0, bHost ? bHost : "", port, bSubject ? bSubject : "",
	     bIssuer ? bIssuer : "", bFp ? bFp : "", bOld ? bOld : "");
	WaitForSingleObject(mc->certEvent, INFINITE);

	free(fp);
	free(oldFp);
	free(bHost);
	free(bSubject);
	free(bIssuer);
	free(bFp);
	free(bOld);
	return mc->quit ? 0 : (DWORD)InterlockedCompareExchange(&mc->certAnswer, 0, 0);
}

static DWORD mc_verify_certificate_ex(freerdp* instance, const char* host, UINT16 port, const char* common_name,
                                      const char* subject, const char* issuer, const char* fingerprint, DWORD flags)
{
	(void)instance;
	(void)common_name;
	return mc_ask_certificate(FALSE, host, port, subject, issuer, fingerprint, NULL, flags);
}

static DWORD mc_verify_changed_certificate_ex(freerdp* instance, const char* host, UINT16 port, const char* common_name,
                                              const char* subject, const char* issuer, const char* new_fingerprint,
                                              const char* old_subject, const char* old_issuer,
                                              const char* old_fingerprint, DWORD flags)
{
	(void)instance;
	(void)common_name;
	(void)old_subject;
	(void)old_issuer;
	return mc_ask_certificate(TRUE, host, port, subject, issuer, new_fingerprint, old_fingerprint, flags);
}

static BOOL mc_client_new(freerdp* instance, rdpContext* context)
{
	mcContext* mc = (mcContext*)context;
	instance->PreConnect = mc_pre_connect;
	instance->PostConnect = mc_post_connect;
	instance->PostDisconnect = mc_post_disconnect;
	instance->AuthenticateEx = mc_authenticate_ex;
	instance->VerifyCertificateEx = mc_verify_certificate_ex;
	instance->VerifyChangedCertificateEx = mc_verify_changed_certificate_ex;
	instance->LoadChannels = freerdp_client_load_channels;

	InitializeCriticalSection(&mc->commandLock);
	InitializeCriticalSection(&mc->clipLock);
	/* Manual reset, cleared before each drain of the queue: WinPR can't make auto-reset events on every platform
	 * (on macOS the event stayed signalled and the main loop spun at 20-30 % CPU). */
	mc->commandEvent = CreateEvent(NULL, TRUE, FALSE, NULL);
	mc->certEvent = CreateEvent(NULL, TRUE, FALSE, NULL);
	return mc->commandEvent && mc->certEvent;
}

static void mc_client_free(freerdp* instance, rdpContext* context)
{
	(void)instance;
	mcContext* mc = (mcContext*)context;
	if (!mc)
		return;
	CloseHandle(mc->commandEvent);
	CloseHandle(mc->certEvent);
	DeleteCriticalSection(&mc->commandLock);
	DeleteCriticalSection(&mc->clipLock);
	free(mc->localClip);
	if (mc->surface)
		munmap(mc->surface, mc->surfaceSize);
	for (mcCommand* c = mc->head; c;)
	{
		mcCommand* next = c->next;
		free(c->line);
		free(c);
		c = next;
	}
}

static int mc_client_entry(RDP_CLIENT_ENTRY_POINTS* ep)
{
	ZeroMemory(ep, sizeof(RDP_CLIENT_ENTRY_POINTS));
	ep->Version = RDP_CLIENT_INTERFACE_VERSION;
	ep->Size = sizeof(RDP_CLIENT_ENTRY_POINTS_V1);
	ep->ContextSize = sizeof(mcContext);
	ep->ClientNew = mc_client_new;
	ep->ClientFree = mc_client_free;
	return 0;
}

/* ------------------------------------------------------------------------------------------- commands */

static void mc_push_command(mcContext* mc, char* line)
{
	mcCommand* c = calloc(1, sizeof(mcCommand));
	if (!c)
	{
		free(line);
		return;
	}
	c->line = line;
	EnterCriticalSection(&mc->commandLock);
	if (mc->tail)
		mc->tail->next = c;
	else
		mc->head = c;
	mc->tail = c;
	LeaveCriticalSection(&mc->commandLock);
	SetEvent(mc->commandEvent);
}

static void mc_resize(mcContext* mc, UINT32 w, UINT32 h)
{
	rdpSettings* settings = mc->common.context.settings;
	if (!mc->disp || !freerdp_settings_get_bool(settings, FreeRDP_DynamicResolutionUpdate))
		return;
	if (w < 200 || h < 200 || w > 8192 || h > 8192 || (w == mc->width && h == mc->height))
		return;
	DISPLAY_CONTROL_MONITOR_LAYOUT layout = { 0 };
	layout.Flags = DISPLAY_CONTROL_MONITOR_PRIMARY;
	layout.Width = w & ~1u;
	layout.Height = h;
	layout.PhysicalWidth = layout.Width;
	layout.PhysicalHeight = h;
	layout.Orientation = ORIENTATION_LANDSCAPE;
	/* Keep the scaling chosen in the connection's settings (/scale-desktop, /scale) when the size changes. */
	UINT32 desktopScale = freerdp_settings_get_uint32(settings, FreeRDP_DesktopScaleFactor);
	UINT32 deviceScale = freerdp_settings_get_uint32(settings, FreeRDP_DeviceScaleFactor);
	layout.DesktopScaleFactor = (desktopScale >= 100 && desktopScale <= 500) ? desktopScale : 100;
	layout.DeviceScaleFactor = (deviceScale == 140 || deviceScale == 180) ? deviceScale : 100;
	mc->disp->SendMonitorLayout(mc->disp, 1, &layout);
}

/* Runs MannyConnect's queued commands on the main (RDP) thread. */
static void mc_process_commands(mcContext* mc)
{
	rdpContext* context = &mc->common.context;
	rdpInput* input = context->input;
	/* Reset before reading the queue: a command pushed after this sets the event again, so none is missed. */
	ResetEvent(mc->commandEvent);
	for (;;)
	{
		EnterCriticalSection(&mc->commandLock);
		mcCommand* c = mc->head;
		if (c)
		{
			mc->head = c->next;
			if (!mc->head)
				mc->tail = NULL;
		}
		LeaveCriticalSection(&mc->commandLock);
		if (!c)
			return;

		unsigned a = 0, b = 0, d = 0;
		char arg[16];
		if (sscanf(c->line, "KEY %u %u %u", &a, &b, &d) == 3)
			freerdp_input_send_keyboard_event_ex(input, a != 0, FALSE, MAKE_RDP_SCANCODE(b & 0xFF, d != 0));
		else if (sscanf(c->line, "MOUSE %u %u %u", &a, &b, &d) == 3)
			freerdp_input_send_mouse_event(input, (UINT16)a, (UINT16)b, (UINT16)d);
		else if (sscanf(c->line, "XMOUSE %u %u %u", &a, &b, &d) == 3)
			freerdp_input_send_extended_mouse_event(input, (UINT16)a, (UINT16)b, (UINT16)d);
		else if (sscanf(c->line, "RESIZE %u %u", &a, &b) == 2)
			mc_resize(mc, a, b);
		else if (strncmp(c->line, "CLIP ", 5) == 0)
			mc_set_local_clipboard(mc, c->line + 5);
		else if (sscanf(c->line, "%15s", arg) == 1 && strcmp(arg, "QUIT") == 0)
		{
			mc->quit = TRUE;
			freerdp_abort_connect_context(context);
		}
		free(c->line);
		free(c);
	}
}

/* Reads MannyConnect's commands. End of input (MannyConnect closed the tab or exited) ends the session. */
static DWORD WINAPI mc_stdin_thread(LPVOID arg)
{
	mcContext* mc = (mcContext*)arg;
	char* line = NULL;
	size_t cap = 0;
	ssize_t n;
	while ((n = getline(&line, &cap, stdin)) >= 0)
	{
		while (n > 0 && (line[n - 1] == '\n' || line[n - 1] == '\r'))
			line[--n] = '\0';
		unsigned answer = 0;
		if (sscanf(line, "CERT %u", &answer) == 1)
		{
			InterlockedExchange(&mc->certAnswer, (LONG)(answer <= 2 ? answer : 0));
			SetEvent(mc->certEvent);
			continue;
		}
		char* copy = _strdup(line);
		if (copy)
			mc_push_command(mc, copy);
	}
	free(line);
	mc->quit = TRUE;
	SetEvent(mc->certEvent);
	mc_push_command(mc, _strdup("QUIT"));
	return 0;
}

/* ------------------------------------------------------------------------------------------- main */

static void mc_report_end(rdpContext* context)
{
	UINT32 error = freerdp_get_last_error(context);
	UINT32 info = freerdp_error_info(context->instance);
	char* name = b64_str(error ? freerdp_get_last_error_name(error) : "");
	char* text = b64_str(error ? freerdp_get_last_error_string(error) : "");
	char* reason = b64_str(info ? freerdp_get_error_info_string(info) : "");
	emit("END %u %u %s %s %s", error, info, name ? name : "", text ? text : "", reason ? reason : "");
	free(name);
	free(text);
	free(reason);
}

/* Reads the connection's arguments from standard input: one per line, up to a line "ARGS-END". Returns a pipe's read
 * end holding them, for FreeRDP's /args-from:fd:, or -1. The buffers are wiped, as they include the password. */
static int mc_read_args_from_stdin(void)
{
	int fds[2];
	if (pipe(fds) != 0)
		return -1;
	char* line = NULL;
	size_t cap = 0;
	ssize_t n;
	BOOL ended = FALSE, ok = TRUE;
	while ((n = getline(&line, &cap, stdin)) >= 0)
	{
		while (n > 0 && (line[n - 1] == '\n' || line[n - 1] == '\r'))
			line[--n] = '\0';
		if (strcmp(line, "ARGS-END") == 0)
		{
			ended = TRUE;
			break;
		}
		line[n++] = '\n';
		/* The arguments are a few kilobytes at most, well under a pipe's buffer, so this doesn't block. */
		if (write(fds[1], line, (size_t)n) != n)
		{
			ok = FALSE;
			break;
		}
	}
	if (line)
	{
		memset(line, 0, cap);
		free(line);
	}
	close(fds[1]);
	if (!ended || !ok)
	{
		close(fds[0]);
		return -1;
	}
	return fds[0];
}

int main(int argc, char* argv[])
{
	if (argc == 2 && strcmp(argv[1], "--version") == 0)
	{
		printf("mannyconnect-rdp %s (FreeRDP %s)\n", MC_VERSION, freerdp_get_version_string());
		return 0;
	}

	signal(SIGPIPE, SIG_IGN);
	InitializeCriticalSection(&g_outLock);

	/* Standard output carries the protocol only: FreeRDP's console log would otherwise print its
	 * info and warning lines there. Send all of it to standard error, which MannyConnect reads as diagnostics. */
	wLog* root = WLog_GetRoot();
	if (root && WLog_SetLogAppenderType(root, WLOG_APPENDER_CONSOLE))
	{
		wLogAppender* appender = WLog_GetLogAppender(root);
		if (appender)
			WLog_ConfigureAppender(appender, "outputstream", (void*)"stderr");
	}

	const char* surfaceDir = getenv("MANNYCONNECT_RDP_SHM_DIR");
	if (!surfaceDir || !*surfaceDir)
	{
		fprintf(stderr, "mannyconnect-rdp is started by MannyConnect; it isn't meant to be run directly.\n");
		return 2;
	}

	RDP_CLIENT_ENTRY_POINTS ep;
	mc_client_entry(&ep);
	rdpContext* context = freerdp_client_context_new(&ep);
	if (!context)
		return 1;
	mcContext* mc = (mcContext*)context;
	g_mc = mc;
	mc->surfaceDir = surfaceDir;
	rdpSettings* settings = context->settings;

	int rc = 1;
	HANDLE stdinThread = NULL;
	DWORD status;
	if (argc == 2 && strcmp(argv[1], "--args-on-stdin") == 0)
	{
		int fd = mc_read_args_from_stdin();
		char fromFd[32];
		(void)snprintf(fromFd, sizeof(fromFd), "/args-from:fd:%d", fd);
		char* args[] = { argv[0], fromFd, NULL };
		/* FreeRDP reads the pipe to the end and closes it. */
		status = fd < 0 ? (DWORD)-1 : freerdp_client_settings_parse_command_line(settings, 2, args, FALSE);
	}
	else
	{
		status = freerdp_client_settings_parse_command_line(settings, argc, argv, FALSE);
		/* Testing only (/args-from:env:): the arguments include the password, so drop them from the environment. */
		unsetenv("MANNYCONNECT_FREERDP_ARGS");
	}
	if (status != 0)
	{
		char* text = b64_str("The connection settings weren't accepted by FreeRDP.");
		emit("END %u 0 %s %s %s", (unsigned)status, "", text ? text : "", "");
		free(text);
		goto out;
	}

	/* Never fall back to prompting on a terminal (there isn't one). */
	freerdp_settings_set_bool(settings, FreeRDP_UseCommonStdioCallbacks, FALSE);
	freerdp_settings_set_bool(settings, FreeRDP_CredentialsFromStdin, FALSE);
	const char* configDir = getenv("MANNYCONNECT_RDP_CONFIG_DIR");
	if (configDir && *configDir)
		freerdp_settings_set_string(settings, FreeRDP_ConfigPath, configDir);

	stdinThread = CreateThread(NULL, 0, mc_stdin_thread, mc, 0, NULL);
	if (!stdinThread)
		goto out;

	freerdp* instance = context->instance;
	if (!freerdp_connect(instance))
	{
		mc_report_end(context);
		goto out;
	}

	while (!freerdp_shall_disconnect_context(context) && !mc->quit)
	{
		HANDLE handles[MAXIMUM_WAIT_OBJECTS] = { 0 };
		DWORD count = freerdp_get_event_handles(context, handles, ARRAYSIZE(handles) - 1);
		if (count == 0)
			break;
		handles[count++] = mc->commandEvent;
		if (WaitForMultipleObjects(count, handles, FALSE, 250) == WAIT_FAILED)
			break;
		mc_process_commands(mc);
		if (mc->quit)
			break;
		if (!freerdp_check_event_handles(context))
		{
			if (client_auto_reconnect_ex(instance, NULL))
				continue;
			break;
		}
	}

	freerdp_disconnect(instance);
	mc_report_end(context);
	rc = 0;

out:
	/* The stdin thread blocks in getline until MannyConnect closes the pipe and still uses the context's lock and
	 * event, so freeing the context under it could abort the process (WinPR's lock checks). The process is about to
	 * exit, which frees everything; only free the context when that thread never started. */
	if (!stdinThread)
		freerdp_client_context_free(context);
	return rc;
}
