cmake_minimum_required(VERSION 3.16)
project(mannyconnect-rdp C)

# FreeRDP 3, WinPR and the client library, built as static libraries by native/build.sh.
find_package(WinPR 3 REQUIRED)
find_package(FreeRDP 3 REQUIRED)
find_package(FreeRDP-Client 3 REQUIRED)

add_executable(mannyconnect-rdp mannyconnect-rdp.c)
set_property(TARGET mannyconnect-rdp PROPERTY C_STANDARD 11)
# Apple clang rejects these anyway; make Linux builds catch them too.
target_compile_options(mannyconnect-rdp PRIVATE -Wall -Werror=implicit-function-declaration -Werror=incompatible-pointer-types)

# Target names differ slightly between FreeRDP 3 releases.
foreach(candidate freerdp-client freerdp-client3)
  if(TARGET ${candidate})
    target_link_libraries(mannyconnect-rdp PRIVATE ${candidate})
    break()
  endif()
endforeach()
foreach(candidate freerdp freerdp3)
  if(TARGET ${candidate})
    target_link_libraries(mannyconnect-rdp PRIVATE ${candidate})
    break()
  endif()
endforeach()
foreach(candidate winpr winpr3)
  if(TARGET ${candidate})
    target_link_libraries(mannyconnect-rdp PRIVATE ${candidate})
    break()
  endif()
endforeach()

if(APPLE)
  target_link_libraries(mannyconnect-rdp PRIVATE "-framework CoreFoundation" "-framework Security"
                        "-framework CoreAudio" "-framework AudioToolbox" "-framework IOKit")
else()
  target_link_libraries(mannyconnect-rdp PRIVATE pthread dl m)
endif()

install(TARGETS mannyconnect-rdp RUNTIME DESTINATION bin)
