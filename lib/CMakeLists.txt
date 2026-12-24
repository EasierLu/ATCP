file(GLOB_RECURSE ATCP_SOURCES "src/*.c")

function(atcp_configure_target target)
    target_compile_features(${target} PUBLIC c_std_99)
    if(ATCP_NO_HEAP)
        target_compile_definitions(${target} PUBLIC ATCP_NO_HEAP)
    endif()
    target_include_directories(${target} PUBLIC
        $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
        $<INSTALL_INTERFACE:include>)
    if(UNIX)
        target_link_libraries(${target} PUBLIC m)
    endif()
endfunction()

add_library(atcp ${ATCP_SOURCES})
add_library(ATCP::atcp ALIAS atcp)
atcp_configure_target(atcp)
if(BUILD_SHARED_LIBS)
    target_compile_definitions(atcp PRIVATE ATCP_BUILDING_DLL)
    set_target_properties(atcp PROPERTIES C_VISIBILITY_PRESET hidden)
    if(WIN32)
        set_target_properties(atcp PROPERTIES PREFIX "")
    endif()
else()
    target_compile_definitions(atcp PUBLIC ATCP_STATIC)
endif()

# 对外仅发布统一接口及其三个依赖。分层调试头依赖源码目录和内部符号。
install(TARGETS atcp EXPORT ATCPTargets
    RUNTIME DESTINATION bin
    LIBRARY DESTINATION lib
    ARCHIVE DESTINATION lib)
install(FILES include/atcp/atcp.h include/atcp/config.h
              include/atcp/platform.h include/atcp/types.h
    DESTINATION include/atcp)
install(EXPORT ATCPTargets NAMESPACE ATCP:: FILE ATCPConfig.cmake
    DESTINATION lib/cmake/ATCP)

if(BUILD_TESTS)
    # DLL 未导出内部符号，仅在构建动态库时另编译测试用静态库。
    if(BUILD_SHARED_LIBS)
        add_library(atcp_static STATIC ${ATCP_SOURCES})
        atcp_configure_target(atcp_static)
        target_compile_definitions(atcp_static PUBLIC ATCP_STATIC)
    else()
        add_library(atcp_static ALIAS atcp)
    endif()
    add_subdirectory(tests)
endif()
