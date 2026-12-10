package com.vibecode.mobile.data

import org.junit.Assert.assertEquals
import org.junit.Test

/**
 * The phone and the PC each work the pairing code out on their own. These vectors pin both to the same answer: the
 * desktop's PhoneSecurityTests checks the same pairs against PhoneEnrolment.ComparisonCode.
 */
class PairingCodeTest {
    @Test
    fun matchesThePcsCode() {
        assertEquals("185749", comparisonCode("app-that-asks-the-pc", "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEfixture"))
        assertEquals("613019", comparisonCode("s3cr3t", "key"))
    }
}
