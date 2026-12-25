.text
.globl x86_extra_ops
.type x86_extra_ops,@function
x86_extra_ops:
    movzbl %dil, %eax
    movswl %si, %ecx
    movslq %edi, %rdx
    cbw
    cwde
    cdqe
    cwd
    cdq
    cqo
    movb %dil, %al
    lea (%rdi), %eax
    movl (%eax), %ecx
    cpuid
    ret
.size x86_extra_ops, .-x86_extra_ops
.section .note.GNU-stack,"",@progbits
