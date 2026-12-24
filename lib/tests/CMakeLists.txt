# 定义测试列表
set(TEST_SOURCES
    test_fft
    test_ring_buffer
    test_qam
    test_ofdm
    test_rs
    test_crc
    test_frame_sync
    test_arq
    test_loopback
    test_reconnect
    test_adaptive_rate
    test_arq_enhanced
    test_link_robustness
    test_streaming
    test_profiles
    test_burst
    test_agc
    test_diff_signal
    test_cfo
    test_sfo
    test_heartbeat
    test_handshake
)

foreach(test_name ${TEST_SOURCES})
    add_executable(${test_name} ${test_name}.c)
    target_link_libraries(${test_name} PRIVATE atcp_static)
    target_include_directories(${test_name} PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/../src)
    add_test(NAME ${test_name} COMMAND ${test_name})
endforeach()

# 只使用已发布头文件和产品目标。Windows 动态构建时使测试程序能直接找到 DLL。
add_executable(test_public_api test_public_api.c)
target_link_libraries(test_public_api PRIVATE ATCP::atcp)
if(WIN32 AND BUILD_SHARED_LIBS)
    set_target_properties(test_public_api PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/..")
endif()
add_test(NAME test_public_api COMMAND test_public_api)

# 长时间扫描需显式启用，默认的快速测试仍包含各场景代表点。
option(ATCP_EXTENDED_TESTS "Run long channel sweeps and sequence-wrap tests" OFF)
if(ATCP_EXTENDED_TESTS)
    add_test(NAME test_streaming_matrix COMMAND test_streaming matrix)
    set_tests_properties(test_streaming_matrix PROPERTIES LABELS "extended")
    foreach(scenario matrix wide analog soak)
        add_test(NAME test_profiles_${scenario} COMMAND test_profiles ${scenario})
        set_tests_properties(test_profiles_${scenario} PROPERTIES LABELS "extended")
    endforeach()
endif()
