// Send the same request as the titlebar close button, without a window manager.
#include <X11/Xlib.h>
#include <stdlib.h>

int main(int count, char **args)
{
    if (count != 2) return 2;
    Display *d = XOpenDisplay(NULL);
    if (d == NULL) return 1;
    Window window = strtoul(args[1], NULL, 10);
    XEvent event = {0};
    event.xclient.type = ClientMessage;
    event.xclient.window = window;
    event.xclient.message_type = XInternAtom(d, "WM_PROTOCOLS", False);
    event.xclient.format = 32;
    event.xclient.data.l[0] = XInternAtom(d, "WM_DELETE_WINDOW", False);
    event.xclient.data.l[1] = CurrentTime;
    int sent = XSendEvent(d, window, False, NoEventMask, &event);
    XSync(d, False);
    XCloseDisplay(d);
    return sent ? 0 : 1;
}
