// OpenJPH, which reads the HTJ2K blocks of a file, prints to the console about a damaged one. The caller of this library gets a code, so it is told to print nothing.
#include <openjph/ojph_message.h>

namespace
{
[[maybe_unused]] const bool s_quiet = (ojph::set_message_level(ojph::OJPH_MSG_NO_MSG), true);
}
