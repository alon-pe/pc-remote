package com.pcremote.pc_remote

import android.os.Build
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyPermanentlyInvalidatedException
import android.security.keystore.KeyProperties
import android.util.Base64
import androidx.biometric.BiometricManager
import androidx.biometric.BiometricManager.Authenticators.BIOMETRIC_STRONG
import androidx.biometric.BiometricPrompt
import androidx.core.content.ContextCompat
import androidx.fragment.app.FragmentActivity
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.PrivateKey
import java.security.Signature
import java.security.spec.ECGenParameterSpec

/**
 * Channel "pcremote/biometric_keys": an EC P-256 key in the Android Keystore that can only sign
 * right after a strong biometric (fingerprint) check. Used for "unlock the PC with your fingerprint".
 *
 * Error codes (PlatformException.code): NO_BIOMETRICS (nothing enrolled), NO_HARDWARE, UNAVAILABLE,
 * NO_KEY, KEY_INVALIDATED (fingerprints changed since the key was made), CANCELLED, LOCKOUT, AUTH_ERROR,
 * KEYSTORE_ERROR, BAD_ARGS.
 */
class BiometricKeys(private val activity: FragmentActivity) : MethodChannel.MethodCallHandler {
    companion object {
        const val CHANNEL = "pcremote/biometric_keys"
        private const val KEYSTORE = "AndroidKeyStore"
    }

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        try {
            when (call.method) {
                "status" -> result.success(availability().first)
                "createKey" -> createKey(call.argument<String>("alias") ?: return badArgs(result), result)
                "hasKey" -> result.success(keyStore().containsAlias(call.argument<String>("alias") ?: return badArgs(result)))
                "deleteKey" -> {
                    val alias = call.argument<String>("alias") ?: return badArgs(result)
                    val ks = keyStore()
                    if (ks.containsAlias(alias)) ks.deleteEntry(alias)
                    result.success(null)
                }
                "sign" -> sign(call, result)
                else -> result.notImplemented()
            }
        } catch (e: Exception) {
            result.error("KEYSTORE_ERROR", e.message ?: e.javaClass.simpleName, null)
        }
    }

    private fun badArgs(result: MethodChannel.Result) = result.error("BAD_ARGS", "Missing argument", null)

    private fun keyStore(): KeyStore = KeyStore.getInstance(KEYSTORE).apply { load(null) }

    /** ("ok" | error code, message). */
    private fun availability(): Pair<String, String> =
        when (BiometricManager.from(activity).canAuthenticate(BIOMETRIC_STRONG)) {
            BiometricManager.BIOMETRIC_SUCCESS -> "ok" to ""
            BiometricManager.BIOMETRIC_ERROR_NONE_ENROLLED -> "NO_BIOMETRICS" to "No fingerprint is set up on this phone."
            BiometricManager.BIOMETRIC_ERROR_NO_HARDWARE -> "NO_HARDWARE" to "This phone has no fingerprint sensor."
            else -> "UNAVAILABLE" to "The fingerprint sensor is not available right now."
        }

    private fun createKey(alias: String, result: MethodChannel.Result) {
        val (status, message) = availability()
        if (status != "ok") return result.error(status, message, null)

        val ks = keyStore()
        if (ks.containsAlias(alias)) ks.deleteEntry(alias)

        val spec = KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
            .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
            .setDigests(KeyProperties.DIGEST_SHA256)
            .setUserAuthenticationRequired(true)
            .setInvalidatedByBiometricEnrollment(true)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            // 0 = a fresh fingerprint for every signature.
            spec.setUserAuthenticationParameters(0, KeyProperties.AUTH_BIOMETRIC_STRONG)
        } else {
            @Suppress("DEPRECATION")
            spec.setUserAuthenticationValidityDurationSeconds(-1)
        }

        val kpg = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, KEYSTORE)
        kpg.initialize(spec.build())
        val pair = kpg.generateKeyPair()
        // X.509 SubjectPublicKeyInfo, DER.
        result.success(Base64.encodeToString(pair.public.encoded, Base64.NO_WRAP))
    }

    private fun sign(call: MethodCall, result: MethodChannel.Result) {
        val alias = call.argument<String>("alias") ?: return badArgs(result)
        val data = Base64.decode(call.argument<String>("data") ?: return badArgs(result), Base64.DEFAULT)
        val title = call.argument<String>("title") ?: "Unlock PC"
        val subtitle = call.argument<String>("subtitle")

        val (status, message) = availability()
        if (status != "ok") return result.error(status, message, null)

        val key = keyStore().getKey(alias, null) as? PrivateKey
            ?: return result.error("NO_KEY", "Fingerprint unlock is not set up on this phone.", null)

        val signature = Signature.getInstance("SHA256withECDSA")
        try {
            signature.initSign(key)
        } catch (e: KeyPermanentlyInvalidatedException) {
            return result.error("KEY_INVALIDATED", "The phone's fingerprints changed. Set up fingerprint unlock again.", null)
        }

        var replied = false
        fun reply(block: () -> Unit) {
            if (replied) return
            replied = true
            block()
        }

        val callback = object : BiometricPrompt.AuthenticationCallback() {
            override fun onAuthenticationSucceeded(r: BiometricPrompt.AuthenticationResult) {
                reply {
                    try {
                        val s = r.cryptoObject?.signature ?: signature
                        s.update(data)
                        result.success(Base64.encodeToString(s.sign(), Base64.NO_WRAP))
                    } catch (e: Exception) {
                        result.error("KEYSTORE_ERROR", e.message ?: e.javaClass.simpleName, null)
                    }
                }
            }

            override fun onAuthenticationError(code: Int, msg: CharSequence) {
                val errorCode = when (code) {
                    BiometricPrompt.ERROR_USER_CANCELED,
                    BiometricPrompt.ERROR_NEGATIVE_BUTTON,
                    BiometricPrompt.ERROR_CANCELED,
                    BiometricPrompt.ERROR_TIMEOUT -> "CANCELLED"
                    BiometricPrompt.ERROR_NO_BIOMETRICS -> "NO_BIOMETRICS"
                    BiometricPrompt.ERROR_LOCKOUT,
                    BiometricPrompt.ERROR_LOCKOUT_PERMANENT -> "LOCKOUT"
                    BiometricPrompt.ERROR_HW_NOT_PRESENT,
                    BiometricPrompt.ERROR_HW_UNAVAILABLE -> "NO_HARDWARE"
                    else -> "AUTH_ERROR"
                }
                reply { result.error(errorCode, msg.toString(), code) }
            }
            // onAuthenticationFailed (one unrecognised finger) is not final: the prompt stays up.
        }

        val info = BiometricPrompt.PromptInfo.Builder()
            .setTitle(title)
            .apply { if (!subtitle.isNullOrEmpty()) setSubtitle(subtitle) }
            .setAllowedAuthenticators(BIOMETRIC_STRONG)
            .setNegativeButtonText("Cancel")
            .setConfirmationRequired(false)
            .build()

        BiometricPrompt(activity, ContextCompat.getMainExecutor(activity), callback)
            .authenticate(info, BiometricPrompt.CryptoObject(signature))
    }
}
