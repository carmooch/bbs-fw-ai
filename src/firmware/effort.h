/*
 * bbs-fw
 *
 * Released under the GPL License, Version 3
 */

#ifndef _EFFORT_H_
#define _EFFORT_H_

#include "intellisense.h"
#include "fwconfig.h"

#include <stdint.h>
#include <stdbool.h>

// Rider effort from PAS edge timing, see effort.c and research/effort.

#define EFFORT_EDGES_PER_REV		(PAS_PULSES_REVOLUTION * 4)

void effort_init() __reentrant;

// Drains queued PAS edges and updates the estimate. Call every app tick.
void effort_process();

// Feeds one PAS edge: ticks since the previous edge plus pin states, as
// pas_read_edges() delivers them. effort_process() calls it; tests may too.
void effort_add_edge(uint16_t entry);

// Wheel speed and its magnets don't come with the edges; effort_process()
// reads them, tests set them here.
void effort_set_wheel_rpm_x10(uint16_t rpm_x10);

// Tells effort sensing whether the throttle or cruise is driving the motor.
// Then the motor can turn the chainring faster than the rider's feet and the
// cranks freewheel, so their speed no longer says anything about the bike:
// no estimate and no learning while set, and a fresh start after.
void effort_set_motor_driven(bool driven);

// True while the estimate can be trusted: magnet pattern learned and
// aligned, pedalling forwards steadily, below effort_max_speed_kph.
bool effort_is_valid();

// Estimated rider power (W) and torque (Nm x10); 0 when not valid.
uint16_t effort_get_rider_power_w();
uint16_t effort_get_rider_torque_nm_x10();

// Rider power for effort assist: the estimate while valid, else the last one
// for up to 5 s after it stopped being valid. False when there's neither.
bool effort_get_assist_power_w(uint16_t* power_w);

// Magnet pattern learning progress, 0-100 (100 = learned).
uint8_t effort_get_learned_percent();

// Ghost pedalling: the cranks turning slower than the bike is turning the
// chainring, so they freewheel and say nothing about effort (read anyway,
// the legs' own unevenness looks like a huge effort). Found from the PAS
// edges per wheel sensor pulse: with the cranks driving that is the gear,
// and only changes in a step (a gear change). True from when it drifts until
// the cranks have caught up with a gear again. No estimate while true.
bool effort_is_freewheeling() __reentrant;

// Feeds one wheel sensor pulse: PAS edges (x16) since the pulse before, as
// speed_sensor_read_pulse() gives them. effort_process() calls it; tests may.
void effort_add_wheel_pulse(uint16_t pas_edges_x16) __reentrant;

// Launch sensing: how hard the rider pushed off from a standstill, as torque
// at the crank (Nm x10). The bike starts from rest with the motor off, so
// how fast the cranks pick up over their first 15 degrees is the rider's
// push alone: torque = bike mass seen from the crank x crank acceleration.
// True from the 5th forward edge of a standing start until the estimate
// above takes over, the pedals stop, or 2.5 s have passed.
bool effort_get_launch_torque_nm_x10(uint16_t* nm_x10) __reentrant;

// --- bench testing (config tool's Bench page) ---

// No learning until the controller is switched off: on a stand, with no
// bike to push, the cranks wobble far more than on the road and would spoil
// the pattern. The config tool's Bench page triggers this (status reads and
// PAS captures).
void effort_block_learning();

// Forgets the learned pattern (in EEPROM too); learning starts over.
bool effort_reset_pattern();

// Records the raw PAS edges (as pas_read_edges() gives them) of the next
// EFFORT_CAPTURE_EDGES edges, for the tool to check the sensor's steadiness.
#define EFFORT_CAPTURE_EDGES		(EFFORT_EDGES_PER_REV * 6)

#define EFFORT_CAPTURE_IDLE			0
#define EFFORT_CAPTURE_RUNNING		1
#define EFFORT_CAPTURE_DONE			2
#define EFFORT_CAPTURE_OVERFLOW		3	// edges were lost: start again

void effort_start_capture();

// Copies up to n captured edges from index first into dst. Returns the
// capture state; *count is how many edges have been captured so far.
uint8_t effort_read_capture(uint16_t first, uint16_t* dst, uint8_t n, uint16_t* count) __reentrant;

// --- the learned pattern, for the tool to show ---

// Copies n segments' shares of a revolution (1/2^20ths) from pattern index
// first into dst, 0 past the end.
void effort_read_pattern(uint8_t first, uint16_t* dst, uint8_t n) __reentrant;

// Revolutions the pattern was learned over (0 = none; stops counting at
// 65535), and v^2 w while learning (m^2/s^2 rad/s) x10.
uint16_t effort_get_learned_revs();
uint16_t effort_get_learned_v2w_x10() __reentrant;

// Where the crank is on the pattern: the pattern index of sensor segment 0,
// or 0xff while it hasn't been found since power-on.
uint8_t effort_get_alignment();

#endif
