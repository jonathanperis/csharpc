// The host's main for a CustomNativeMain (--splitinit) program (tests/hosting.sh, #294): the program's Main is
// __managed__Main; an export may be called before it (the runtime initializes on that first call) and after it returns.
#include <stdio.h>

int __managed__Main(int argc, char** argv);
int app_callback(int);

int main(int argc, char** argv) {
    printf("host: start\n"); fflush(stdout);
    printf("host: callback %d\n", app_callback(1)); fflush(stdout);
    int rc = __managed__Main(argc, argv);
    printf("host: __managed__Main returned %d\n", rc); fflush(stdout);
    printf("host: callback %d\n", app_callback(2)); fflush(stdout);
    return rc + 10;
}
