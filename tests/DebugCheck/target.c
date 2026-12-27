// Built several ways by DebugCheck
#include <stdio.h>
#include <string.h>
#include <unistd.h>

int counter = 0;
const char *secret = "open sesame";

int check(const char *in) { counter++; return strcmp(in, secret) == 0; }
void overflow(void) { char buffer[64]; ssize_t n = read(0, buffer, 400); printf("read %zd\n", n); }

int main(int argc, char **argv) {
  if (argc > 1 && !strcmp(argv[1], "crash")) { overflow(); return 0; }
  if (argc > 1 && !strcmp(argv[1], "loop")) for (;;) { counter++; usleep(1000); }
  printf("%s\n", check(argc > 1 ? argv[1] : "") ? "yes" : "no");
  return 3;
}
